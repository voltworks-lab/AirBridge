using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using AirBridge.Windows.Models;
using AirBridge.Windows.Services;
using AirBridge.Windows.ViewModels;
using Microsoft.Win32;

namespace AirBridge.Windows;

public partial class MainWindow : Window
{
    private readonly SettingsService _settingsService = new();
    private AppSettings _settings;
    private readonly WifiProfileGuardService _wifiGuard = new();
    private readonly FirewallService _firewall = new();
    private readonly TransferServerService _server;
    private readonly TransferClientService _client = new();
    private readonly DeviceDiscoveryService _discovery;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _linkTimer;
    private readonly DispatcherTimer _stallTimer;
    private readonly WlanNotificationWatcher _wlanWatcher = new();

    // A peer can go silent without closing its socket (USB tether reset, phone suspended).
    // Without this the card keeps showing the last speed forever.
    private const int StallSeconds = 30;
    private readonly Dictionary<string, (long Bytes, DateTime At)> _stallMarks = [];
    private PeerTransport _peerTransport = PeerTransport.Unknown;
    private DateTime _peerTransportCheckedUtc = DateTime.MinValue;

    private readonly ObservableCollection<TransferItemViewModel> _transfers = [];
    private readonly ObservableCollection<ActiveDeviceInfo> _activeDevices = [];
    private readonly Dictionary<string, TransferItemViewModel> _transferIndex = [];
    private readonly List<string> _queuedSendPaths = [];
    private CancellationTokenSource? _activeTransferCts;
    private bool _isTransferring;
    private string _lastAutoPeerHost = "192.168.49.1";

    private bool _linkCheckBusy;
    private int _consecutiveLinkFailures;
    // The phone locks an IP out after 5 wrong PINs, so never retry a PIN it already rejected.
    private string _lastRejectedPin = string.Empty;
    private DateTimeOffset _pinLockedUntilUtc = DateTimeOffset.MinValue;
    private bool _lastPeerOk;
    private string _lastPeerName = string.Empty;
    private string _lastPeerBand = string.Empty;
    private long _lastPeerRttMs;
    private string _lastPeerError = string.Empty;
    private DateTimeOffset? _lastPeerCheckUtc;
    private string _lastIncomingIp = string.Empty;
    private string _lastIncomingName = string.Empty;
    private DateTimeOffset? _lastIncomingUtc;
    // Retry the reverse probe while the phone keeps contacting us, at most every 20 s:
    // the phone may not have stored our trust offer on the first attempt.
    private readonly Dictionary<string, DateTimeOffset> _reverseProbedAt = [];

    private const int MaxTrustedPeers = 16;
    private readonly object _trustLock = new();
    private const string BaseWindowTitle = "AirBridge — Quick Wi-Fi File Transfer";
    private WifiTelemetry _lastTelemetry = new();

    private static string NewTrustToken() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public MainWindow()
    {
        InitializeComponent();

        _settings = _settingsService.Load();

        // Show the saved palette state on the rail button before the user clicks it.
        UpdateThemeTooltip(RailTheme);
        App.RequestAccent(_settings.AccentPreset);
        UpdateAccentChips();
        ApplyThemePreferences();

        _server = new TransferServerService(_settings.ReceiveDirectory, () => _wifiGuard.GetCurrentTelemetry())
        {
            DeviceName = _settings.DeviceName,
            RequirePin = _settings.RequirePin
        };
        _server.ProgressChanged += OnTransferProgress;
        _server.LogMessage += AppendLog;

        // Trust tokens let a phone reconnect after restarts without the rotating PIN.
        _server.IsTrustedToken = token =>
        {
            lock (_trustLock) { return _settings.TrustedPeerTokens.Contains(token, StringComparer.Ordinal); }
        };
        _server.PersistTrustToken = (token, name) =>
        {
            lock (_trustLock)
            {
                if (_settings.TrustedPeerTokens.Contains(token, StringComparer.Ordinal)) return;
                _settings.TrustedPeerTokens.Add(token);
                if (_settings.TrustedPeerTokens.Count > MaxTrustedPeers) _settings.TrustedPeerTokens.RemoveAt(0);
                _settingsService.Save(_settings);
            }
            AppendLog(string.IsNullOrWhiteSpace(name)
                ? "Trusted a new phone; future reconnects skip the PIN."
                : $"Trusted '{name}'; future reconnects skip the PIN.");
        };
        _server.RevokeTrustToken = token =>
        {
            lock (_trustLock)
            {
                if (_settings.TrustedPeerTokens.RemoveAll(t => string.Equals(t, token, StringComparison.Ordinal)) > 0)
                {
                    _settingsService.Save(_settings);
                }
            }
        };

        _client.ParallelStreams = _settings.ParallelStreams;
        _client.ParallelThresholdBytes = _settings.ParallelThresholdMb * 1024L * 1024L;
        _client.TrustToken = string.IsNullOrWhiteSpace(_settings.LastPeerTrustToken)
            ? NewTrustToken()
            : _settings.LastPeerTrustToken;
        // Offer this token to phones that authenticate to us, so they can trust us back.
        _server.TrustOfferProvider = () => _client.TrustToken;
        // Remember the token the phone presents so "Forget" can remove it from our list too.
        _server.PeerTokenSeen = token =>
        {
            if (string.Equals(_settings.LastPeerRemoteToken, token, StringComparison.Ordinal)) return;
            _settings.LastPeerRemoteToken = token;
            _settingsService.Save(_settings);
        };
        _client.ProgressChanged += OnTransferProgress;

        _discovery = new DeviceDiscoveryService(() =>
        {
            var t = _wifiGuard.GetCurrentTelemetry();
            return new DiscoveryBeacon
            {
                DeviceName = _settings.DeviceName,
                Platform = "Windows",
                Port = _server.IsRunning ? _server.Port : _settings.ServerPort,
                Band = t.IsConnected ? t.Band : "LAN",
                IsTransferring = _isTransferring,
                RequirePin = _settings.RequirePin
            };
        },
        () =>
        {
            var gw = WifiProfileGuardService.GetActiveWifiGatewayIp();
            return string.IsNullOrWhiteSpace(gw) ? Array.Empty<string>() : [gw];
        });
        _discovery.IsEnabled = _settings.EnableDiscovery;
        _discovery.DevicesChanged += OnActiveDevicesChanged;

        _server.PeerActivityDetected += (ip, name, platform, status) =>
        {
            var t = _wifiGuard.GetCurrentTelemetry();
            _discovery.RegisterPeerActivity(ip, name, platform, _settings.ServerPort, t.Band, status);
            Dispatcher.BeginInvoke(() =>
            {
                _lastIncomingIp = ip;
                _lastIncomingName = string.IsNullOrWhiteSpace(name) ? "Phone" : name;
                _lastIncomingUtc = DateTimeOffset.UtcNow;
                RefreshConnectionStatus();
                ScheduleReverseConnect(ip, _lastIncomingName);
            });
        };

        TxtReceiveDir.Text = _settings.ReceiveDirectory;
        ChkAutoRestoreWifi.IsChecked = _settings.AutoRestoreWifi;
        if (!string.IsNullOrWhiteSpace(_settings.LastPeerHost))
        {
            TxtPeerHost.Text = _settings.LastPeerHost;
        }
        TxtPeerPort.Text = (_settings.LastPeerPort is >= 1 and <= 65535
            ? _settings.LastPeerPort
            : _settings.ServerPort).ToString();
        TxtPeerPin.Text = _settings.LastPeerPin;
        ListTransfers.ItemsSource = _transfers;
        ListActiveDevices.ItemsSource = _activeDevices;

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _telemetryTimer.Tick += (_, _) => RefreshTelemetry();

        _linkTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _linkTimer.Tick += async (_, _) =>
        {
            RefreshConnectionStatus();
            if (!_linkCheckBusy && !_isTransferring && _consecutiveLinkFailures < 2 &&
                !string.IsNullOrWhiteSpace(TxtPeerHost.Text))
            {
                await CheckLinkAsync(manual: false);
            }
        };

        // Cheap idle check (2 s tick, no work when nothing is running).
        _stallTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _stallTimer.Tick += (_, _) => CheckStalledTransfers();

        // Editing the target should always allow an immediate retry.
        TxtPeerHost.TextChanged += (_, _) => _consecutiveLinkFailures = 0;
        TxtPeerPort.TextChanged += (_, _) => _consecutiveLinkFailures = 0;
        TxtPeerPin.TextChanged += (_, _) =>
        {
            _consecutiveLinkFailures = 0;
            // A new PIN deserves a fresh attempt; the server-side lockout itself is time based.
            _lastRejectedPin = string.Empty;
        };

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (FindResource("PulseLiveDotStoryboard") is Storyboard pulse && RenderCapability.Tier >> 16 >= 2)
        {
            // Skip perpetual animations on software-rendered machines: they redraw the
            // whole window every frame and can eat a full CPU core.
            _pulseStoryboard = pulse;
            pulse.Begin(this, true);
            UpdateAmbientAnimations();
        }

        MoveRailIndicator(RailTransfer, animate: false);
        App.ThemeChanged += OnThemeChanged;

        RefreshFirewallBanner();
        RefreshTelemetry();
        _telemetryTimer.Start();
        _linkTimer.Start();
        _stallTimer.Start();

        // Abandoned .part files from crashed/hung transfers used to pile up (6 x 1.5 GB).
        // Resume state only lives in memory, so after a restart nothing can continue an
        // older part file: anything not touched in the last 10 minutes is garbage.
        int purged = _server.PurgeStalePartFiles(TimeSpan.FromMinutes(10));
        if (purged > 0)
        {
            AppendLog($"Cleaned up {purged} abandoned partial file(s) from earlier transfers.");
        }

        // A new network profile (e.g. a hotspot coming up as "Public") can invalidate the
        // firewall assumption at any time, so re-check whenever the address changes.
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        // Native Wi-Fi notifications replace fast polling for signal/connection changes.
        _wlanWatcher.StateChanged += OnWlanStateChanged;
        _wlanWatcher.TryStart();

        var pending = _wifiGuard.TryLoadPendingSnapshot();
        if (pending is not null)
        {
            AppendLog($"Detected un-restored temporary hotspot snapshot ('{pending.TemporarySsid}'). Restoring '{pending.PreviousSsid}'...");
            string msg = await _wifiGuard.RestorePreviousWifiAsync();
            AppendLog(msg);
            RefreshTelemetry();
        }

        StartOrRestartServer();
        _discovery.Start();

        var gw = WifiProfileGuardService.GetActiveWifiGatewayIp();
        if (!string.IsNullOrWhiteSpace(gw) && TxtPeerHost.Text.Trim() == "192.168.49.1")
        {
            TxtPeerHost.Text = gw;
            _lastAutoPeerHost = gw;
        }

        RefreshConnectionStatus();
        // Only auto-probe when we have something to authenticate with: a PIN-less check
        // against a phone that requires a PIN counts as a failed attempt and feeds its lockout.
        if (!string.IsNullOrWhiteSpace(TxtPeerHost.Text) &&
            (!string.IsNullOrWhiteSpace(TxtPeerPin.Text) ||
             !string.IsNullOrWhiteSpace(_settings.LastPeerTrustToken)))
        {
            _ = CheckLinkAsync(manual: false);
        }
    }

    private void StartOrRestartServer()
    {
        _server.DeviceName = _settings.DeviceName;
        _server.RequirePin = _settings.RequirePin;
        try
        {
            _server.Start(_settings.ServerPort);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            AppendLog($"Port {_settings.ServerPort} unavailable ({ex.Message}); falling back to a temporary port.");
            try
            {
                _server.Start(0);
            }
            catch (Exception fallbackEx)
            {
                AppendLog($"Could not start transfer server: {fallbackEx.Message}");
                return;
            }
        }
        TxtServerPin.Text = _settings.RequirePin ? _server.Pin : "Off (Direct)";
        RefreshLocalIpsAndQr();
        RefreshConnectionStatus();
    }

    private void RefreshLocalIpsAndQr()
    {
        var ips = TransferServerService.GetLocalLanIPv4Addresses();
        if (ips.Count == 0) ips.Add("127.0.0.1");

        string? prev = CmbLocalIps.SelectedItem as string;
        CmbLocalIps.ItemsSource = ips;
        CmbLocalIps.SelectedItem = prev is not null && ips.Contains(prev) ? prev : ips[0];
        UpdateQrCode();
    }

    private void UpdateQrCode()
    {
        if (CmbLocalIps.SelectedItem is not string ip || !_server.IsRunning) return;

        var telemetry = _wifiGuard.GetCurrentTelemetry();
        var payload = new PairingPayload
        {
            Host = ip,
            Port = _server.Port,
            Pin = _server.Pin,
            Band = telemetry.Band,
            Ssid = telemetry.Ssid,
            DeviceName = _settings.DeviceName,
            Platform = "Windows"
        };

        string json = JsonSerializer.Serialize(payload);
        ImgQrCode.Source = QrCodeGenerator.RenderBitmap(json, pixelsPerModule: 5, quietZoneModules: 3);
        TxtServerUrl.Text = _settings.RequirePin
            ? $"http://{ip}:{_server.Port}/?pin={_server.Pin}"
            : $"http://{ip}:{_server.Port}/";
    }

    private bool TryReadPeerEndpoint(out string host, out int port, out string pin)
    {
        host = TxtPeerHost.Text.Trim();
        port = int.TryParse(TxtPeerPort.Text.Trim(), out int p) ? p : 57890;
        pin = TxtPeerPin.Text.Trim();
        return host.Length > 0;
    }

    private void PersistPeerTarget(string host, int port, string pin)
    {
        if (string.IsNullOrWhiteSpace(host)) return;
        host = host.Trim();
        string token = _client.TrustToken;
        if (string.Equals(_settings.LastPeerHost, host, StringComparison.OrdinalIgnoreCase) &&
            _settings.LastPeerPort == port &&
            string.Equals(_settings.LastPeerPin, pin, StringComparison.Ordinal) &&
            string.Equals(_settings.LastPeerTrustToken, token, StringComparison.Ordinal))
        {
            return;
        }
        _settings.LastPeerHost = host;
        _settings.LastPeerPort = port;
        _settings.LastPeerPin = pin;
        _settings.LastPeerTrustToken = token;
        _settingsService.Save(_settings);
    }

    private static string FormatEta(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return "--";
        if (seconds < 60) return $"{seconds:F0}s";
        if (seconds < 3600) return $"{(int)(seconds / 60)}m {(int)(seconds % 60)}s";
        return $"{(int)(seconds / 3600)}h {((int)(seconds % 3600) / 60)}m";
    }

    private static string AgeLabel(DateTimeOffset? at)
    {
        if (at is null) return "never";
        int sec = Math.Max(0, (int)(DateTimeOffset.UtcNow - at.Value).TotalSeconds);
        return sec <= 1 ? "just now" : $"{sec}s ago";
    }

    /// <summary>
    /// Points a dependency property at a theme resource instead of copying the current
    /// brush value, so the element follows light/dark switches automatically.
    /// </summary>
    private static void BindThemeBrush(FrameworkElement target, DependencyProperty property, string key)
        => target.SetResourceReference(property, key);

    private void SetConnection(string state, string detail, string colorKey)
    {
        TxtConnState.Text = state;
        TxtConnDetail.Text = detail;
        BindThemeBrush(ConnDot, System.Windows.Shapes.Shape.FillProperty, colorKey);
        // Keep the summary banner in sync with the verified state instead of a stale text.
        TxtLinkSummary.Text = detail;
    }

    /// <summary>
    /// Connection card: proves the phone is reachable over HTTP, not just broadcasting beacons.
    /// </summary>
    private void RefreshConnectionStatus()
    {
        TxtServerState.Text = _server.IsRunning
            ? $"Server: :{_server.Port} • {(_settings.RequirePin ? "PIN on" : "direct")}"
            : "Server: offline";

        // Never claim "Wi-Fi" when the bytes actually travel over the USB cable.
        TryReadPeerEndpoint(out string peerHost, out _, out _);
        TxtLinkTitle.Text = ResolvePeerTransport(peerHost) switch
        {
            PeerTransport.UsbTether => "Connected over USB tether (cable)",
            PeerTransport.Ethernet => "Connected over Ethernet",
            PeerTransport.Wifi => "Connected via direct Wi-Fi hotspot",
            _ => peerHost.Length > 0 ? "Connected to phone" : "Connected via direct Wi-Fi hotspot"
        };

        var muted = "TextMuted";
        var success = "SuccessGreen";
        var danger = "DangerRed";

        if (!_server.IsRunning)
        {
            SetConnection("Server offline", "The transfer server is not running; restart the app.", muted);
            return;
        }

        TryReadPeerEndpoint(out string host, out int port, out _);
        if (host.Length == 0)
        {
            SetConnection("No phone selected", "Pick a device below or enter its IP, then tap Check Link.", muted);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (_lastPeerCheckUtc is { } checkedAt && (now - checkedAt) < TimeSpan.FromSeconds(30))
        {
            if (_lastPeerOk)
            {
                string rtt = _lastPeerRttMs > 0 ? $" • {_lastPeerRttMs} ms" : string.Empty;
                SetConnection($"Connected to {_lastPeerName}",
                    $"{host}:{port} • {_lastPeerBand}{rtt} • checked {AgeLabel(checkedAt)}", success);
                return;
            }

            if (!string.IsNullOrWhiteSpace(_lastPeerError))
            {
                SetConnection("Not connected", $"{host}:{port} • {_lastPeerError}", danger);
                return;
            }
        }

        // The phone may have contacted us first (pull/upload); that is also a live link.
        if (_lastIncomingUtc is { } incomingAt && (now - incomingAt) < TimeSpan.FromSeconds(30))
        {
            string who = string.IsNullOrWhiteSpace(_lastIncomingName) ? _lastIncomingIp : _lastIncomingName;
            SetConnection($"Phone connected ({who})",
                $"{_lastIncomingIp} → this PC • {AgeLabel(incomingAt)}", success);
            return;
        }

        SetConnection("Not verified yet", $"{host}:{port} • tap Check Link to test the phone.", muted);
    }

    private async Task CheckLinkAsync(bool manual, string? pinOverride = null)
    {
        if (_linkCheckBusy || !_server.IsRunning) return;
        if (!TryReadPeerEndpoint(out string host, out int port, out string pin))
        {
            if (manual) AppendLog("Enter the phone IP or select an Active Device first.");
            RefreshConnectionStatus();
            return;
        }

        // Auto probes pass an empty PIN so a missing trust token can never burn an attempt.
        string fieldPin = pin;
        pin = pinOverride ?? pin;

        var nowCheck = DateTimeOffset.UtcNow;
        if (_pinLockedUntilUtc > nowCheck)
        {
            int wait = (int)Math.Ceiling((_pinLockedUntilUtc - nowCheck).TotalSeconds);
            _lastPeerCheckUtc = nowCheck;
            _lastPeerError = $"The phone locked this PC out after wrong PIN attempts. Wait {wait} s, then enter the current PIN from the phone.";
            if (manual) AppendLog(_lastPeerError);
            RefreshConnectionStatus();
            return;
        }

        if (pin.Length > 0 && string.Equals(pin, _lastRejectedPin, StringComparison.Ordinal))
        {
            _lastPeerCheckUtc = nowCheck;
            _lastPeerError = "That PIN was already rejected. Read the current PIN on the phone before retrying.";
            if (manual) AppendLog(_lastPeerError);
            RefreshConnectionStatus();
            return;
        }

        _linkCheckBusy = true;
        BtnCheckLink.IsEnabled = false;
        bool wasOk = _lastPeerOk;
        if (manual)
        {
            _consecutiveLinkFailures = 0;
            AppendLog($"Checking link to {host}:{port}...");
        }

        try
        {
            var sw = Stopwatch.StartNew();
            var info = await _client.PairAsync(host, port, pin, CancellationToken.None);
            sw.Stop();

            _lastPeerOk = true;
            _lastPeerName = string.IsNullOrWhiteSpace(info.DeviceName) ? host : info.DeviceName;
            _lastPeerBand = info.Band;
            _lastPeerRttMs = sw.ElapsedMilliseconds;
            _lastPeerError = string.Empty;
            _lastPeerCheckUtc = DateTimeOffset.UtcNow;

            // Remember the phone's token when it offers one: that lets the phone connect
            // back to this PC without a PIN, in either direction.
            if (_client.LastTrustOffer is { Length: >= 16 } offeredToken)
            {
                lock (_trustLock)
                {
                    if (!_settings.TrustedPeerTokens.Contains(offeredToken, StringComparer.Ordinal))
                    {
                        _settings.TrustedPeerTokens.Add(offeredToken);
                        if (_settings.TrustedPeerTokens.Count > MaxTrustedPeers)
                        {
                            _settings.TrustedPeerTokens.RemoveAt(0);
                        }
                        _settingsService.Save(_settings);
                    }
                }
            }

            PersistPeerTarget(host, port, fieldPin);
            _discovery.RegisterPeerActivity(host, _lastPeerName, info.Platform, port, info.Band, "Connected");
            _consecutiveLinkFailures = 0;
            if (manual || !wasOk)
            {
                AppendLog($"Link verified: {_lastPeerName} ({info.Platform}, {info.Band}) at {host}:{port} in {_lastPeerRttMs} ms.");
            }
        }
        catch (Exception ex)
        {
            _lastPeerOk = false;
            _lastPeerError = FormatTransferError(ex, pin);
            _lastPeerCheckUtc = DateTimeOffset.UtcNow;
            // A rejected PIN must not be retried in a loop: the phone locks out after 5 tries.
            bool authFailure = ex is System.Net.Http.HttpRequestException hre &&
                               hre.StatusCode == System.Net.HttpStatusCode.Unauthorized;
            if (authFailure)
            {
                _lastRejectedPin = pin;
            }
            if (ex is PeerPinLockedOutException locked)
            {
                _pinLockedUntilUtc = DateTimeOffset.UtcNow.AddSeconds(locked.RetryAfterSeconds);
            }
            _consecutiveLinkFailures = authFailure || ex is PeerPinLockedOutException
                ? 2
                : _consecutiveLinkFailures + 1;
            if (manual || wasOk)
            {
                AppendLog($"Link check failed: {_lastPeerError}");
            }
        }
        finally
        {
            _linkCheckBusy = false;
            BtnCheckLink.IsEnabled = true;
            RefreshConnectionStatus();
        }
    }

    private async void BtnCheckLink_Click(object sender, RoutedEventArgs e) => await CheckLinkAsync(manual: true);

    /// <summary>Drops the remembered phone and revokes its token on the peer when reachable.</summary>
    private async void BtnForgetPeer_Click(object sender, RoutedEventArgs e)
    {
        string host = _settings.LastPeerHost;
        // The remembered host can be empty after an earlier Forget while the phone still
        // polls us; fall back to the address it last contacted us from.
        if (string.IsNullOrWhiteSpace(host))
        {
            host = _lastIncomingIp;
        }
        int port = _settings.LastPeerPort;
        // Discovery knows the phone's current port even if its server had to move.
        var discovered = _activeDevices.FirstOrDefault(d =>
            string.Equals(d.IpAddress, host, StringComparison.OrdinalIgnoreCase));
        if (discovered is not null)
        {
            port = discovered.Port;
        }
        string oldToken = _client.TrustToken;
        if (string.IsNullOrWhiteSpace(oldToken))
        {
            oldToken = _settings.LastPeerTrustToken;
        }

        if (!string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(oldToken))
        {
            await _client.RevokeTrustAsync(host, port, oldToken, CancellationToken.None);
        }

        // Forget is mutual: also drop the phone's token (and its in-session IP trust)
        // here, otherwise the phone could still connect back without a PIN.
        _server.ForgetPeer(host);
        lock (_trustLock)
        {
            if (!string.IsNullOrWhiteSpace(_settings.LastPeerRemoteToken))
            {
                _settings.TrustedPeerTokens.RemoveAll(t =>
                    string.Equals(t, _settings.LastPeerRemoteToken, StringComparison.Ordinal));
                _settings.LastPeerRemoteToken = string.Empty;
            }
        }

        _settings.LastPeerHost = string.Empty;
        _settings.LastPeerPin = string.Empty;
        _settings.LastPeerTrustToken = string.Empty;
        _settingsService.Save(_settings);

        _client.TrustToken = NewTrustToken();
        _lastPeerOk = false;
        _lastPeerError = string.Empty;
        _lastPeerCheckUtc = null;
        _lastPeerName = string.Empty;
        _lastPeerBand = string.Empty;
        _lastPeerRttMs = 0;
        _consecutiveLinkFailures = 0;
        TxtPeerHost.Text = string.Empty;
        TxtPeerPin.Text = string.Empty;
        RefreshConnectionStatus();
        AppendLog("Forgot the remembered phone.");
    }

    private void OnActiveDevicesChanged(IReadOnlyList<ActiveDeviceInfo> devices)
    {
        Dispatcher.BeginInvoke(() =>
        {
            // Beacons arrive every second; rebuilding the list each time forces a full
            // layout/render pass. Only touch the UI when something actually changed.
            bool changed = devices.Count != _activeDevices.Count;
            if (!changed)
            {
                for (int i = 0; i < devices.Count; i++)
                {
                    var a = devices[i];
                    var b = _activeDevices[i];
                    if (a.DeviceId != b.DeviceId || a.DeviceName != b.DeviceName ||
                        a.IpAddress != b.IpAddress || a.Port != b.Port ||
                        a.Status != b.Status || a.Band != b.Band)
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (changed)
            {
                _activeDevices.Clear();
                foreach (var d in devices)
                {
                    _activeDevices.Add(d);
                }
            }
            TxtActiveDeviceBadge.Text = devices.Count == 1 ? "1 Active" : $"{devices.Count} Active";
            TxtNoActiveDevices.Visibility = devices.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // Do not auto-target a discovered device: a spoofed beacon must never become
            // the transfer destination without an explicit user click.
            // But if we are already targeting this same IP and its server moved to a new
            // port (app restart), adopt the port reported by discovery and retry once.
            if (TryReadPeerEndpoint(out string host, out int currentPort, out _) &&
                !_lastPeerOk && !string.IsNullOrWhiteSpace(_lastPeerError))
            {
                foreach (var d in devices)
                {
                    if (d.Port == currentPort ||
                        !string.Equals(d.IpAddress, host, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    TxtPeerPort.Text = d.Port.ToString();
                    _lastPeerCheckUtc = null;
                    AppendLog($"'{host}' is now listening on port {d.Port}; retrying link check.");
                    _ = CheckLinkAsync(manual: false);
                    break;
                }
            }
        });
    }

    private void BtnUseActiveDevice_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is ActiveDeviceInfo dev)
        {
            TxtPeerHost.Text = dev.IpAddress;
            TxtPeerPort.Text = dev.Port.ToString();
            _lastAutoPeerHost = dev.IpAddress;
            _lastPeerCheckUtc = null;
            _lastPeerOk = false;
            _lastPeerError = string.Empty;
            _consecutiveLinkFailures = 0;

            // A PIN the phone already rejected only burns more attempts (5 → lockout).
            if (string.Equals(TxtPeerPin.Text.Trim(), _lastRejectedPin, StringComparison.Ordinal))
            {
                TxtPeerPin.Clear();
            }

            string pin = TxtPeerPin.Text.Trim();
            PersistPeerTarget(dev.IpAddress, dev.Port, pin);

            if (dev.RequirePin && pin.Length == 0)
            {
                AppendLog($"Selected '{dev.DeviceName}' ({dev.IpAddress}:{dev.Port}). Enter the PIN shown on the phone, then tap Check Link.");
                TxtPeerPin.Focus();
                RefreshConnectionStatus();
                return;
            }

            AppendLog(dev.RequirePin
                ? $"Selected '{dev.DeviceName}' ({dev.IpAddress}:{dev.Port}). Checking the entered PIN..."
                : $"Selected '{dev.DeviceName}' ({dev.IpAddress}:{dev.Port}) — ready for direct transfer (no PIN required).");
            RefreshConnectionStatus();
            _ = CheckLinkAsync(manual: true);
        }
    }

    /// <summary>
    /// The phone proved it can reach this PC. Try the reverse direction too: the PC's token
    /// is offered on every authenticated response, so once the phone stored it a PIN-less
    /// probe connects back automatically. An empty PIN never counts as a failed attempt.
    /// </summary>
    private void ScheduleReverseConnect(string ip, string name)
    {
        if (_isTransferring || _lastPeerOk) return;
        var now = DateTimeOffset.UtcNow;
        if (_reverseProbedAt.TryGetValue(ip, out var lastProbe) &&
            now - lastProbe < TimeSpan.FromSeconds(20))
        {
            return;
        }
        _reverseProbedAt[ip] = now;
        // Never redirect a target the user picked for another device.
        if (!string.IsNullOrWhiteSpace(TxtPeerHost.Text) &&
            !string.Equals(TxtPeerHost.Text.Trim(), ip, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            // Give the phone time to process the trust offer from the response it just got.
            await Task.Delay(2500);
            await Dispatcher.BeginInvoke(async () =>
            {
                if (_isTransferring || _lastPeerOk || _linkCheckBusy) return;
                var dev = _activeDevices.FirstOrDefault(d =>
                    string.Equals(d.IpAddress, ip, StringComparison.OrdinalIgnoreCase));
                TxtPeerHost.Text = ip;
                TxtPeerPort.Text = (dev?.Port ?? 57890).ToString();
                AppendLog($"'{name}' connected to this PC; checking the reverse link automatically...");
                await CheckLinkAsync(manual: false, pinOverride: string.Empty);
            });
        });
    }

    private void RailTransfer_Click(object sender, RoutedEventArgs e)
    {
        MoveRailIndicator(RailTransfer);
        MainScroll.ScrollToTop();
    }

    private void RailActivity_Click(object sender, RoutedEventArgs e)
    {
        MoveRailIndicator(RailActivity);
        CardActivity.BringIntoView();
    }

    private void RailSettings_Click(object sender, RoutedEventArgs e)
    {
        MoveRailIndicator(RailSettings);
        BtnOpenSettings_Click(sender, e);
    }

    /// <summary>Manual light/dark switch; overrides the system default until restart.</summary>
    /// <summary>
    /// Manual theme switch. Every click visibly flips the palette (dark ⇄ light);
    /// right-click returns to following Windows.
    /// </summary>
    private void RailTheme_Click(object sender, RoutedEventArgs e)
    {
        bool currentlyLight = FindResource("BgPrimary") is SolidColorBrush b &&
                              (b.Color.R + b.Color.G + b.Color.B) >= 384;
        _settings.ThemeOverride = currentlyLight ? "dark" : "light";
        _settingsService.Save(_settings);
        App.RequestThemeOverride(_settings.ThemeOverride);
        ApplyTitleBarTheme();
        UpdateThemeTooltip(sender as FrameworkElement);
    }

    private void RailTheme_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        _settings.ThemeOverride = string.Empty;
        _settingsService.Save(_settings);
        App.RequestThemeOverride(string.Empty);
        ApplyTitleBarTheme();
        UpdateThemeTooltip(sender as FrameworkElement);
    }

    private void UpdateThemeTooltip(FrameworkElement? target)
    {
        var fe = target ?? RailTheme;
        fe.ToolTip = _settings.ThemeOverride switch
        {
            "dark" => "Theme: Dark (click for Light, right-click to follow Windows)",
            "light" => "Theme: Light (click for Dark, right-click to follow Windows)",
            _ => "Theme: Follow Windows (click to switch)"
        };
    }

    /// <summary>Slides the luminous pill to the selected rail entry.</summary>
    private void MoveRailIndicator(FrameworkElement target, bool animate = true)
    {
        double y = target.TranslatePoint(new Point(0, 0), RailHost).Y + 1;
        if (animate)
        {
            var anim = new DoubleAnimation(y, TimeSpan.FromMilliseconds(350))
            {
                EasingFunction = SpatialFastEase()
            };
            RailIndicatorTransform.BeginAnimation(TranslateTransform.YProperty, anim);
        }
        else
        {
            RailIndicatorTransform.Y = y;
        }

        foreach (var btn in new[] { RailTransfer, RailActivity, RailSettings })
        {
            if (btn == target)
            {
                btn.Foreground = Brushes.White;
            }
            else
            {
                // A copied brush would keep the old palette's color after a theme switch.
                BindThemeBrush(btn, Control.ForegroundProperty, "TextPrimary");
            }
        }
    }

    private static CubicBezierEase SpatialFastEase() => new()
    {
        EasingMode = EasingMode.EaseIn,
        X1 = 0.42,
        Y1 = 1.67,
        X2 = 0.21,
        Y2 = 0.90
    };

    private static CubicBezierEase ColorFastEase() => new()
    {
        EasingMode = EasingMode.EaseIn,
        X1 = 0.31,
        Y1 = 0.94,
        X2 = 0.34,
        Y2 = 1.00
    };

    private void DropZone_MouseDown(object sender, MouseButtonEventArgs e) => BtnAddFiles_Click(sender, e);

    /// <summary>Idle-safe: the ambient pulse only runs while the window is active and visible.</summary>
    private Storyboard? _pulseStoryboard;

    private bool CanRunAmbient =>
        RenderCapability.Tier >> 16 >= 2 && IsActive && WindowState != WindowState.Minimized && _isTransferring;

    private void UpdateAmbientAnimations()
    {
        if (_pulseStoryboard is null) return;
        if (CanRunAmbient)
        {
            _pulseStoryboard.Begin(this, true);
        }
        else
        {
            // Stop, don't pause: a paused clock keeps the dot mid-frame and the
            // animation still costs composition time.
            _pulseStoryboard.Stop(this);
        }
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        RefreshTelemetry();
        UpdateAmbientAnimations();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        UpdateAmbientAnimations();
    }

    private void Window_StateChanged(object? sender, EventArgs e) => UpdateAmbientAnimations();

    private void DropZone_DragEnter(object sender, DragEventArgs e)    {
        var dur = TimeSpan.FromMilliseconds(350);
        var ease = SpatialFastEase();
        DropScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.04, dur) { EasingFunction = ease });
        DropScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.04, dur) { EasingFunction = ease });
        DropGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ColorFastEase() });
    }

    private void DropZone_DragLeave(object sender, DragEventArgs e)
    {
        var dur = TimeSpan.FromMilliseconds(350);
        var ease = SpatialFastEase();
        DropScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, dur) { EasingFunction = ease });
        DropScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, dur) { EasingFunction = ease });
        DropGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(200)) { EasingFunction = ColorFastEase() });
    }

    /// <summary>Flowing shimmer while a transfer is running.</summary>
    private void UpdateShimmer(bool active)
    {
        if (active)
        {
            TransferShimmerHost.Visibility = Visibility.Visible;
            if (TransferShimmerTransform.HasAnimatedProperties) return;
            var anim = new DoubleAnimation(-150, 900, TimeSpan.FromSeconds(1.6))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            Timeline.SetDesiredFrameRate(anim, 24);
            TransferShimmerTransform.BeginAnimation(TranslateTransform.XProperty, anim);
        }
        else
        {
            TransferShimmerTransform.BeginAnimation(TranslateTransform.XProperty, null);
            TransferShimmerHost.Visibility = Visibility.Collapsed;
        }
    }

    private void OnThemeChanged()    {
        Dispatcher.Invoke(() =>
        {
            ApplyTitleBarTheme();
            var fade = new DoubleAnimationUsingKeyFrames();
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(0.55, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90))));
            fade.KeyFrames.Add(new EasingDoubleKeyFrame(1.0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(320))));
            BeginAnimation(OpacityProperty, fade);
        });
    }

    // Dark title bar support (DWMWA_USE_IMMERSIVE_DARK_MODE).
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private const int DwmwaUseImmersiveDarkMode = 20;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyTitleBarTheme();
    }

    private void ApplyTitleBarTheme()
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            bool dark = FindResource("BgPrimary") is SolidColorBrush b &&
                        (b.Color.R + b.Color.G + b.Color.B) < 384;
            int value = dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
        }
        catch
        {
            // Older Windows builds ignore the attribute.
        }
    }

    /// <summary>Wi-Fi state/signal notification from wlanapi (worker thread).</summary>
    private void OnWlanStateChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            RefreshTelemetry();
            RefreshConnectionStatus();
        });
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RefreshFirewallBanner();
            RefreshTelemetry();
            // The PC's address may have changed with the network; keep a hint in sync.
            string gw = WifiProfileGuardService.GetActiveWifiGatewayIp();
            if (!string.IsNullOrWhiteSpace(gw) && TxtPeerHost.Text.Trim() == _lastAutoPeerHost)
            {
                TxtPeerHost.Text = gw;
                _lastAutoPeerHost = gw;
            }
        });
    }

    private void RefreshFirewallBanner()
    {
        var status = _firewall.CheckFirewallStatus();
        if (status.IsFullyConfigured)
        {
            TxtFirewallStatus.Text = "Firewall: Allowed ✓";
            BindThemeBrush(TxtFirewallStatus, TextBlock.ForegroundProperty, "SuccessGreen");
            BtnFixFirewall.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtFirewallStatus.Text = "Firewall: Rule Missing";
            BindThemeBrush(TxtFirewallStatus, TextBlock.ForegroundProperty, "WarnAmber");
            BtnFixFirewall.Visibility = Visibility.Visible;
        }
    }

    private void RefreshTelemetry()
    {
        var t = _wifiGuard.GetCurrentTelemetry();
        _lastTelemetry = t;
        var pending = _wifiGuard.TryLoadPendingSnapshot();

        if (pending is not null)
        {
            TxtWifiStatus.Text = $"Hotspot Active ({t.Ssid}) | Saved: {pending.PreviousSsid}";
            BindThemeBrush(TxtWifiStatus, TextBlock.ForegroundProperty, "WarnAmber");
            BtnRestoreWifi.Visibility = Visibility.Visible;
        }
        else if (t.IsConnected)
        {
            string label = string.IsNullOrWhiteSpace(t.Ssid) ? "Connected" : t.Ssid;
            TxtWifiStatus.Text = $"Wi-Fi Guard: {label}";
            BindThemeBrush(TxtWifiStatus, TextBlock.ForegroundProperty, "SuccessGreen");
            BtnRestoreWifi.Visibility = Visibility.Collapsed;
        }
        else
        {
            TxtWifiStatus.Text = "Wi-Fi: Disconnected";
            BindThemeBrush(TxtWifiStatus, TextBlock.ForegroundProperty, "TextMuted");
            BtnRestoreWifi.Visibility = Visibility.Collapsed;
        }

        if (t.IsConnected)
        {
            if (t.LocationPermissionBlocked)
            {
                TxtSignalStatus.Text = $"{t.Band} • {t.RxRateMbps} Mbps";
                BindThemeBrush(TxtSignalStatus, TextBlock.ForegroundProperty, "TextPrimary");
            }
            else
            {
                TxtSignalStatus.Text = $"{t.Band} • {t.SignalQuality}% ({t.EstimatedRssiDbm} dBm) • {t.RxRateMbps}/{t.TxRateMbps} Mbps";
                BindThemeBrush(TxtSignalStatus, TextBlock.ForegroundProperty,
                    t.IsWeakFiveGhzSignal ? "WarnAmber" : "TextPrimary");
            }
        }
        else
        {
            TxtSignalStatus.Text = $"Band: {t.Band}";
            BindThemeBrush(TxtSignalStatus, TextBlock.ForegroundProperty, "TextMuted");
        }

        if (_settings.WeakSignalAlert && t.IsConnected && (t.Band == "2.4 GHz" || (t.RxRateMbps > 0 && t.RxRateMbps <= 150)))
        {
            TxtSignalWarning.Text = $"Wi-Fi link speed is {t.RxRateMbps} Mbps ({t.Band}) — max speed caps around ~3.5–5 MB/s. For 15–45 MB/s, turn OFF Phone Wi-Fi while Hotspot is ON (so the phone doesn't fall back to 2.4 GHz) and keep devices within 2–3 m.";
            SignalWarningBanner.Visibility = Visibility.Visible;
        }
        else if (_settings.WeakSignalAlert && t.IsWeakFiveGhzSignal)
        {
            TxtSignalWarning.Text = $"5 GHz signal dropped to {t.SignalQuality}% ({t.EstimatedRssiDbm} dBm). Move within 2–3 m for maximum Wi-Fi 5 speed.";
            SignalWarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            SignalWarningBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void BtnOpenSettings_Click(object sender, RoutedEventArgs e)
    {
        TxtSetDeviceName.Text = _settings.DeviceName;
        TxtSetPort.Text = _settings.ServerPort.ToString();
        TxtSetStreams.Text = _settings.ParallelStreams.ToString();
        TxtSetThresholdMb.Text = _settings.ParallelThresholdMb.ToString();
        ChkSetAutoTune.IsChecked = _settings.AutoTune;
        ApplyAutoTuneUi();
        ChkSetAutoRestore.IsChecked = _settings.AutoRestoreWifi;
        ChkSetWeakSignal.IsChecked = _settings.WeakSignalAlert;
        ChkSetDiscovery.IsChecked = _settings.EnableDiscovery;
        ChkSetRequirePin.IsChecked = _settings.RequirePin;

        SettingsOverlay.Visibility = Visibility.Visible;
        var anim = new DoubleAnimation(440, 0, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        SettingsDrawerTransform.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    private void BtnCloseSettings_Click(object sender, RoutedEventArgs e) => CloseSettingsDrawer();

    private void BtnAccent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string preset) return;
        _settings.AccentPreset = preset;
        _settingsService.Save(_settings);
        App.RequestAccent(preset);
        UpdateAccentChips();
    }

    /// <summary>Marks the active accent preset; uses live resource references so it survives theme swaps.</summary>
    private void UpdateAccentChips()
    {
        foreach (var (chip, preset) in new[]
        {
            (BtnAccentNothing, "nothing"),
            (BtnAccentMono, "mono"),
            (BtnAccentAmber, "amber")
        })
        {
            if (preset == _settings.AccentPreset)
                chip.SetResourceReference(Control.BackgroundProperty, "TonalBlueBg");
            else
                chip.SetResourceReference(Control.BackgroundProperty, "BgCard");
        }
    }

    /// <summary>Pushes the saved font style, dot density and corner radius into app resources.</summary>
    private void ApplyThemePreferences()
    {
        ApplyFontStyle(_settings.FontStyle);
        ApplyDotDensity(_settings.DotDensityScale);
        ApplyCornerRadius(_settings.CornerRadius);

        // Reflect saved values in the controls without re-triggering the handlers.
        _themePrefsLoading = true;
        foreach (ComboBoxItem item in FontStyleCombo.Items)
        {
            if (item.Tag as string == _settings.FontStyle) item.IsSelected = true;
        }
        DotDensitySlider.Value = Math.Clamp(_settings.DotDensityScale, 0.5, 2.0);
        CornerRadiusSlider.Value = Math.Clamp(_settings.CornerRadius, 2, 20);
        DotDensityValueText.Text = $"{DotDensitySlider.Value:0.0}x";
        CornerRadiusValueText.Text = $"{CornerRadiusSlider.Value:0} px";
        _themePrefsLoading = false;
    }

    private bool _themePrefsLoading;

    private void OnFontStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FontStyleCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag) return;
        ApplyFontStyle(tag);
        // Fires once during XAML load, before settings exist; only persist real user changes.
        if (_themePrefsLoading || _settings is null) return;
        _settings.FontStyle = tag;
        _settingsService.Save(_settings);
    }

    private static void ApplyFontStyle(string style)
    {
        var family = style switch
        {
            "Mono" => new FontFamily("Cascadia Mono, Consolas"),
            "DotMatrix" => new FontFamily("Consolas"),
            _ => new FontFamily("Segoe UI")
        };
        Application.Current.Resources["UiFontFamily"] = family;
    }

    private void OnDotDensityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        ApplyDotDensity(e.NewValue);
        DotDensityValueText.Text = $"{e.NewValue:0.0}x";
        if (_themePrefsLoading) return;
        _settings.DotDensityScale = e.NewValue;
        _settingsService.Save(_settings);
    }

    private void ApplyDotDensity(double scale)
    {
        scale = Math.Clamp(scale, 0.5, 2.0);
        Application.Current.Resources["DotDensityScale"] = scale;

        double tileSize = Math.Clamp(12.0 / scale, 6.0, 24.0);
        double dotRadius = Math.Clamp(1.4 * Math.Sqrt(scale), 0.9, 2.4);

        // Resource brushes are frozen once loaded, so publish a fresh brush per change.
        var brush = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, tileSize, tileSize),
            ViewportUnits = BrushMappingMode.Absolute,
            Drawing = new GeometryDrawing
            {
                Brush = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)),
                Geometry = new EllipseGeometry(new Point(tileSize / 2.0, tileSize / 2.0), dotRadius, dotRadius)
            }
        };
        Application.Current.Resources["DotPatternBrush"] = brush;

        // Keep the header halftone wave in sync with the chosen density.
        HeaderWave.DotSpacing = Math.Clamp(26.0 / scale, 12.0, 44.0);
        HeaderWave.MaxRadius = dotRadius;
    }

    private void OnCornerRadiusChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        ApplyCornerRadius(e.NewValue);
        CornerRadiusValueText.Text = $"{e.NewValue:0} px";
        if (_themePrefsLoading) return;
        _settings.CornerRadius = e.NewValue;
        _settingsService.Save(_settings);
    }

    private static void ApplyCornerRadius(double radius)
    {
        double card = Math.Clamp(radius, 2, 20);
        Application.Current.Resources["CardCornerRadius"] = new CornerRadius(card);
        Application.Current.Resources["ControlCornerRadius"] = new CornerRadius(Math.Max(2.0, card - 4.0));
    }
    private void SettingsScrim_MouseDown(object sender, MouseButtonEventArgs e) => CloseSettingsDrawer();

    private void CloseSettingsDrawer()
    {
        var anim = new DoubleAnimation(0, 440, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        anim.Completed += (_, _) => SettingsOverlay.Visibility = Visibility.Collapsed;
        SettingsDrawerTransform.BeginAnimation(TranslateTransform.XProperty, anim);
    }

    private void ChkSetAutoTune_Changed(object sender, RoutedEventArgs e) => ApplyAutoTuneUi();

    private void BtnStreamsMinus_Click(object sender, RoutedEventArgs e) => StepStreams(-1);

    private void BtnStreamsPlus_Click(object sender, RoutedEventArgs e) => StepStreams(1);

    private void StepStreams(int delta)
    {
        int current = int.TryParse(TxtSetStreams.Text.Trim(), out int v) ? v : 4;
        TxtSetStreams.Text = Math.Clamp(current + delta, 1, 8).ToString();
    }

    private void BtnEditDeviceName_Click(object sender, RoutedEventArgs e)
    {
        TxtSetDeviceName.Focus();
        TxtSetDeviceName.SelectAll();
    }

    private void ApplyAutoTuneUi()
    {
        // Fields stay editable: with auto-tune on they show the measured-best values,
        // and saving anything else simply turns auto-tune off.
        if (ChkSetAutoTune.IsChecked == true)
        {
            TxtSetStreams.Text = "4";
            TxtSetThresholdMb.Text = "4";
        }
    }

    private void BtnSaveSettings_Click(object sender, RoutedEventArgs e)
    {
        string newName = TxtSetDeviceName.Text.Trim();
        int newPort = int.TryParse(TxtSetPort.Text.Trim(), out int p) && p is >= 1024 and <= 65535 ? p : 57890;
        bool autoTune = ChkSetAutoTune.IsChecked == true;
        int newStreams = int.TryParse(TxtSetStreams.Text.Trim(), out int s) ? Math.Clamp(s, 1, 8) : 4;
        int newThresh = int.TryParse(TxtSetThresholdMb.Text.Trim(), out int t) ? Math.Clamp(t, 1, 128) : 4;
        // Typing your own turbo values means you no longer want auto-tune.
        if (autoTune && (newStreams != 4 || newThresh != 4)) autoTune = false;
        ChkSetAutoTune.IsChecked = autoTune;

        bool portChanged = newPort != _settings.ServerPort;
        _settings.DeviceName = string.IsNullOrWhiteSpace(newName) ? Environment.MachineName : newName;
        _settings.ServerPort = newPort;
        _settings.AutoTune = autoTune;
        _settings.ParallelStreams = newStreams;
        _settings.ParallelThresholdMb = newThresh;
        _settings.AutoRestoreWifi = ChkSetAutoRestore.IsChecked == true;
        _settings.WeakSignalAlert = ChkSetWeakSignal.IsChecked == true;
        _settings.EnableDiscovery = ChkSetDiscovery.IsChecked == true;
        _settings.RequirePin = ChkSetRequirePin.IsChecked == true;
        _settingsService.Save(_settings);

        _client.ParallelStreams = _settings.ParallelStreams;
        _client.ParallelThresholdBytes = _settings.ParallelThresholdMb * 1024L * 1024L;
        _discovery.IsEnabled = _settings.EnableDiscovery;
        ChkAutoRestoreWifi.IsChecked = _settings.AutoRestoreWifi;
        _server.DeviceName = _settings.DeviceName;
        _server.RequirePin = _settings.RequirePin;

        if (portChanged)
        {
            StartOrRestartServer();
        }
        else
        {
            TxtServerPin.Text = _settings.RequirePin ? _server.Pin : "Off (Direct)";
            UpdateQrCode();
        }

        RefreshTelemetry();
        RefreshConnectionStatus();
        AppendLog($"Saved settings (Device: '{_settings.DeviceName}', Streams: {_settings.ParallelStreams}x, Port: {_settings.ServerPort}).");
        CloseSettingsDrawer();
    }

    private void CmbLocalIps_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateQrCode();

    private void BtnRestartServer_Click(object sender, RoutedEventArgs e) => StartOrRestartServer();

    private void BtnCopyUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(TxtServerUrl.Text))
        {
            Clipboard.SetText(TxtServerUrl.Text);
            AppendLog("Copied browser fallback URL to clipboard.");
        }
    }

    private async void BtnFixFirewall_Click(object sender, RoutedEventArgs e)
    {
        AppendLog("Requesting Administrator permission to add Windows Defender Firewall rules...");
        bool ok = await _firewall.AddFirewallRulesElevatedAsync(serverPort: _settings.ServerPort);
        RefreshFirewallBanner();
        AppendLog(ok
            ? "Windows Defender Firewall Inbound & Outbound rules added."
            : "Firewall rule update cancelled or failed.");
    }

    private async void BtnRestoreWifi_Click(object sender, RoutedEventArgs e)
    {
        BtnRestoreWifi.IsEnabled = false;
        try
        {
            string msg = await _wifiGuard.RestorePreviousWifiAsync();
            AppendLog(msg);
            RefreshTelemetry();
            RefreshLocalIpsAndQr();
        }
        finally
        {
            BtnRestoreWifi.IsEnabled = true;
        }
    }

    private void BtnParsePayload_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var payload = TransferClientService.ParsePairingInput(TxtPairingInput.Text);
            TxtHotspotSsid.Text = payload.Ssid ?? string.Empty;
            TxtHotspotPass.Text = payload.Password ?? string.Empty;
            TxtPeerHost.Text = payload.Host;
            TxtPeerPort.Text = payload.Port.ToString();
            TxtPeerPin.Text = payload.Pin;
            AppendLog($"Parsed pairing payload for '{payload.DeviceName}' ({payload.Host}:{payload.Port}).");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Invalid Pairing Payload", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private bool TryGetPeerEndpoint(out string host, out int port, out string pin)
    {
        host = TxtPeerHost.Text.Trim();
        port = int.TryParse(TxtPeerPort.Text.Trim(), out int p) ? p : 57890;
        pin = TxtPeerPin.Text.Trim();

        if (string.IsNullOrWhiteSpace(host))
        {
            MessageBox.Show(this, "Enter the Phone IP address or click 'Use' on an Active Device.", "Phone IP Required", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        return true;
    }

    private static string FormatTransferError(Exception ex, string pin)
    {
        if (ex is PeerPinLockedOutException locked)
        {
            return $"The phone locked this PC out after repeated wrong PIN attempts. Wait {locked.RetryAfterSeconds} s, then enter the current PIN shown on the phone.";
        }
        if (ex is System.Net.Http.HttpRequestException hre &&
            hre.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            return string.IsNullOrWhiteSpace(pin)
                ? "Remote phone requires a 6-digit PIN. Enter the PIN shown on your phone, or turn off 'Require 6-Digit Pairing PIN' in the phone's AirBridge Settings."
                : "The phone rejected that PIN. It changes whenever the phone's server restarts - read the current PIN on the phone.";
        }
        return ex.Message;
    }

    private async void BtnConnectHotspot_Click(object sender, RoutedEventArgs e)
    {
        if (!BtnConnectHotspot.IsEnabled) return;
        string ssid = TxtHotspotSsid.Text.Trim();
        string pass = TxtHotspotPass.Text;
        if (!TryGetPeerEndpoint(out string host, out int port, out string pin)) return;

        SetTransferButtonsEnabled(false);
        _activeTransferCts = new CancellationTokenSource();

        try
        {
            if (!string.IsNullOrEmpty(ssid))
            {
                AppendLog($"Saving current Wi-Fi profile and connecting to hotspot '{ssid}'...");
                var snap = await _wifiGuard.ConnectToTemporaryHotspotAsync(ssid, pass, _activeTransferCts.Token);
                AppendLog($"Connected to '{ssid}' (saved previous Wi-Fi: '{snap.PreviousSsid}').");
                RefreshTelemetry();
                RefreshLocalIpsAndQr();
            }

            AppendLog($"Verifying AirBridge peer at {host}:{port}...");
            var info = await _client.PairAsync(host, port, pin, _activeTransferCts.Token);
            _discovery.RegisterPeerActivity(host, info.DeviceName, info.Platform, port, info.Band, "Paired");
            PersistPeerTarget(host, port, pin);
            _lastPeerOk = true;
            _lastPeerName = string.IsNullOrWhiteSpace(info.DeviceName) ? host : info.DeviceName;
            _lastPeerBand = info.Band;
            _lastPeerRttMs = 0;
            _lastPeerError = string.Empty;
            _lastPeerCheckUtc = DateTimeOffset.UtcNow;
            RefreshConnectionStatus();
            AppendLog($"Paired with {info.DeviceName} ({info.Platform}, {info.Band}).");
        }
        catch (Exception ex)
        {
            string msg = FormatTransferError(ex, pin);
            AppendLog($"Connect/Pair failed: {msg}");
            MessageBox.Show(this, msg, "Connection Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetTransferButtonsEnabled(true);
        }
    }

    private async void BtnPullRemoteFiles_Click(object sender, RoutedEventArgs e)
    {
        if (!TryGetPeerEndpoint(out string host, out int port, out string pin)) return;
        PersistPeerTarget(host, port, pin);

        SetTransferButtonsEnabled(false);
        _isTransferring = true;
        _activeTransferCts = new CancellationTokenSource();
        bool switchedHotspot = _wifiGuard.TryLoadPendingSnapshot() is not null;

        try
        {
            var files = await _client.ListRemoteFilesAsync(host, port, pin, _activeTransferCts.Token);
            if (files.Count == 0)
            {
                AppendLog("Phone has no files queued for download.");
                return;
            }

            AppendLog($"Downloading {files.Count} file(s) from {host}:{port} ({_settings.ParallelStreams}x parallel)...");
            foreach (var file in files)
            {
                string saved = await _client.DownloadFileAsync(host, port, pin, file, _server.ReceiveDirectory, _activeTransferCts.Token);
                AppendLog($"Saved: {saved}");
            }
        }
        catch (Exception ex)
        {
            string msg = FormatTransferError(ex, pin);
            AppendLog($"Pull failed: {msg}");
            MessageBox.Show(this, msg, "Pull Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isTransferring = false;
            if (switchedHotspot && ChkAutoRestoreWifi.IsChecked == true)
            {
                string msg = await _wifiGuard.RestorePreviousWifiAsync();
                AppendLog(msg);
                RefreshTelemetry();
            }
            SetTransferButtonsEnabled(true);
        }
    }

    private async void BtnPushToPeer_Click(object sender, RoutedEventArgs e)
    {
        if (_queuedSendPaths.Count == 0)
        {
            MessageBox.Show(this, "Add files to the queue first.", "No Files Queued", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!TryGetPeerEndpoint(out string host, out int port, out string pin)) return;
        PersistPeerTarget(host, port, pin);

        SetTransferButtonsEnabled(false);
        _isTransferring = true;
        _activeTransferCts = new CancellationTokenSource();
        bool switchedHotspot = _wifiGuard.TryLoadPendingSnapshot() is not null;

        try
        {
            foreach (string path in _queuedSendPaths.ToArray())
            {
                await _client.UploadFileAsync(host, port, pin, path, _activeTransferCts.Token);
                AppendLog($"Pushed: {Path.GetFileName(path)}");
            }
        }
        catch (Exception ex)
        {
            string msg = FormatTransferError(ex, pin);
            AppendLog($"Push failed: {msg}");
            MessageBox.Show(this, msg, "Push Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _isTransferring = false;
            if (switchedHotspot && ChkAutoRestoreWifi.IsChecked == true)
            {
                string msg = await _wifiGuard.RestorePreviousWifiAsync();
                AppendLog(msg);
                RefreshTelemetry();
            }
            SetTransferButtonsEnabled(true);
        }
    }

    private void SetTransferButtonsEnabled(bool enabled)
    {
        BtnConnectHotspot.IsEnabled = enabled;
        BtnPullRemoteFiles.IsEnabled = enabled;
        BtnPushToPeer.IsEnabled = enabled;
        BtnCancelTransfer.IsEnabled = !enabled;
        BtnPauseTransfer.IsEnabled = !enabled;
        if (enabled)
        {
            BtnPauseTransfer.Content = "Pause";
            _client.Resume();
        }
    }

    private void BtnPauseTransfer_Click(object sender, RoutedEventArgs e)
    {
        if (_client.IsPaused)
        {
            _client.Resume();
            BtnPauseTransfer.Content = "Pause";
            AppendLog("Transfer resumed.");
        }
        else
        {
            _client.Pause();
            BtnPauseTransfer.Content = "Resume";
            AppendLog("Transfer paused; completed chunks are kept.");
        }
    }

    private void BtnCancelTransfer_Click(object sender, RoutedEventArgs e)
    {
        AppendLog("Cancelling transfer...");
        _activeTransferCts?.Cancel();
        _server.CancelActiveTransfers();
        BtnCancelTransfer.IsEnabled = false;
    }

    private void BtnAddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = "Select files to send or share" };
        if (dlg.ShowDialog(this) == true)
        {
            QueueFiles(dlg.FileNames);
        }
    }

    private void DropZone_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void DropZone_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            QueueFiles(files);
        }
    }

    private void QueueFiles(IEnumerable<string> paths)
    {
        foreach (string path in paths)
        {
            if (!File.Exists(path) || _queuedSendPaths.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            var entry = _server.AddSharedFile(path);
            _queuedSendPaths.Add(path);
            ListSharedFiles.Items.Add($"{entry.Name} ({TransferItemViewModel.FormatBytes(entry.Size)})");
        }
        AppendLog($"Queue now has {_queuedSendPaths.Count} file(s) ready to share/push.");
    }

    private void BtnClearShared_Click(object sender, RoutedEventArgs e)
    {
        _queuedSendPaths.Clear();
        _server.ClearSharedFiles();
        ListSharedFiles.Items.Clear();
        AppendLog("Cleared outbound file queue.");
    }

    private void BtnBrowseReceiveDir_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select destination folder for received files" };
        if (dlg.ShowDialog(this) == true)
        {
            _server.ReceiveDirectory = dlg.FolderName;
            _settings.ReceiveDirectory = dlg.FolderName;
            _settingsService.Save(_settings);
            Directory.CreateDirectory(dlg.FolderName);
            TxtReceiveDir.Text = dlg.FolderName;
            AppendLog($"Receive folder set to: {dlg.FolderName}");
        }
    }

    private void BtnOpenReceiveDir_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(_server.ReceiveDirectory);
        Process.Start(new ProcessStartInfo
        {
            FileName = _server.ReceiveDirectory,
            UseShellExecute = true
        });
    }

    private void OnTransferProgress(TransferProgressEvent ev)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_transferIndex.TryGetValue(ev.TransferId, out var vm))
            {
                vm = new TransferItemViewModel
                {
                    TransferId = ev.TransferId,
                    FileName = ev.FileName,
                    Direction = ev.Direction,
                    TotalBytes = ev.TotalBytes,
                    State = ev.State
                };
                _transferIndex[ev.TransferId] = vm;
                _transfers.Insert(0, vm);
            }

            vm.BytesTransferred = ev.BytesTransferred;
            vm.SpeedMBps = ev.SpeedMBps;
            vm.State = ev.State;
            vm.Sha256Verified = ev.Sha256Verified;
            vm.ErrorMessage = ev.ErrorMessage;

            // Any progress event resets the stall clock; the watchdog only fires when the
            // peer stops talking entirely.
            if (ev.State == TransferState.Transferring)
            {
                _stallMarks[vm.TransferId] = (vm.BytesTransferred, DateTime.UtcNow);
            }
            else
            {
                _stallMarks.Remove(vm.TransferId);
            }

            UpdateShimmer(ev.State == TransferState.Transferring);
            UpdateAmbientAnimations();

            // Aggregate speed + ETA for all running transfers.
            RefreshAggregateSpeed();

            // While minimized the window title and the taskbar button are the only
            // visible transfer indicators, so mirror speed and progress there.
            var shell = TaskbarItemInfo ??= new TaskbarItemInfo();
            if (ev.State == TransferState.Transferring)
            {
                double pct = ev.TotalBytes > 0
                    ? Math.Clamp(ev.BytesTransferred * 100.0 / ev.TotalBytes, 0, 100)
                    : 0;
                Title = $"AirBridge — {ev.SpeedMBps:F1} MB/s • {pct:F0}% • {ev.FileName}";
                shell.ProgressState = TaskbarItemProgressState.Normal;
                shell.ProgressValue = pct / 100.0;
            }
            else if (ev.State is TransferState.Completed or TransferState.Failed or TransferState.Cancelled)
            {
                shell.ProgressState = TaskbarItemProgressState.None;
                Title = BaseWindowTitle;
            }
        });
    }

    /// <summary>
    /// Which local adapter actually reaches the peer.
    /// </summary>
    private PeerTransport ResolvePeerTransport(string? peerIp)
    {
        if (DateTime.UtcNow - _peerTransportCheckedUtc < TimeSpan.FromSeconds(5))
        {
            return _peerTransport;
        }
        _peerTransportCheckedUtc = DateTime.UtcNow;
        _peerTransport = PeerTransportResolver.Resolve(peerIp);
        return _peerTransport;
    }

    /// <summary>
    /// Aggregate throughput for the transfer header. The link label names the adapter that
    /// actually carries the bytes, so a slow number is never blamed on the wrong layer.
    /// </summary>
    private void RefreshAggregateSpeed()
    {
        var active = _transfers.Where(t => t.State == TransferState.Transferring).ToList();
        if (active.Count == 0)
        {
            TxtAggregateSpeed.Text = string.Empty;
            return;
        }

        double totalSpeed = active.Sum(t => t.SpeedMBps);
        long remaining = active.Sum(t => Math.Max(0, t.TotalBytes - t.BytesTransferred));
        string eta = totalSpeed > 0.1
            ? $" • ETA {FormatEta(remaining / (totalSpeed * 1_048_576.0))}"
            : string.Empty;

        string peerIp = _lastIncomingIp.Length > 0 ? _lastIncomingIp : TxtPeerHost.Text;
        string link = ResolvePeerTransport(peerIp) switch
        {
            PeerTransport.UsbTether => " • USB tether (cable, ~22 MB/s cap)",
            PeerTransport.Wifi when _lastTelemetry.IsConnected =>
                $" • {_lastTelemetry.Band} {_lastTelemetry.RxRateMbps} Mbps PHY",
            PeerTransport.Ethernet => " • Ethernet",
            _ when _lastTelemetry.IsConnected => $" • {_lastTelemetry.Band} {_lastTelemetry.RxRateMbps} Mbps PHY",
            _ => string.Empty
        };
        TxtAggregateSpeed.Text = $"{totalSpeed:F1} MB/s{link}{eta}";
    }

    /// <summary>
    /// Marks a transfer failed when its peer stops sending without closing the socket.
    /// Otherwise the card stays "transferring" at a frozen speed indefinitely.
    /// </summary>
    private void CheckStalledTransfers()
    {
        if (_transfers.Count == 0) return;

        DateTime now = DateTime.UtcNow;
        bool changed = false;

        foreach (var vm in _transfers.Where(t => t.State == TransferState.Transferring).ToList())
        {
            if (!_stallMarks.TryGetValue(vm.TransferId, out var mark))
            {
                _stallMarks[vm.TransferId] = (vm.BytesTransferred, now);
                continue;
            }

            if ((now - mark.At).TotalSeconds < StallSeconds) continue;

            _stallMarks.Remove(vm.TransferId);
            vm.State = TransferState.Failed;
            vm.SpeedMBps = 0;
            vm.ErrorMessage =
                $"Link stalled — no data for {StallSeconds}s (peer or Wi-Fi dropped). " +
                "Retry and it resumes from the last received chunk.";
            AppendLog($"Transfer stalled at {TransferItemViewModel.FormatBytes(vm.BytesTransferred)} — link went silent.");
            changed = true;
        }

        if (!changed) return;

        bool stillActive = _transfers.Any(t => t.State == TransferState.Transferring);
        UpdateShimmer(stillActive);
        UpdateAmbientAnimations();
        RefreshAggregateSpeed();
        if (!stillActive)
        {
            Title = BaseWindowTitle;
            (TaskbarItemInfo ??= new TaskbarItemInfo()).ProgressState = TaskbarItemProgressState.None;
        }
    }

    private void AppendLog(string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            TxtLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
            TxtLog.ScrollToEnd();
            TxtLog.BeginAnimation(OpacityProperty, new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(180)));
        });
    }

    private bool _closingConfirmed;
    private bool _restoreRunning;

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closingConfirmed) return;

        // WPF tears the process down at the first await, which used to cut off the
        // Wi-Fi restore mid-flight. Cancel the close, finish the restore, then close.
        e.Cancel = true;
        if (_restoreRunning) return;
        _restoreRunning = true;

        // Hide immediately so closing feels instant; the restore finishes underneath.
        Hide();

        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _wlanWatcher.StateChanged -= OnWlanStateChanged;
        _wlanWatcher.Dispose();
        App.ThemeChanged -= OnThemeChanged;
        _telemetryTimer.Stop();
        _linkTimer.Stop();
        _stallTimer.Stop();
        _activeTransferCts?.Cancel();
        _discovery.Dispose();
        _server.Dispose();
        _client.Dispose();

        try
        {
            if (_wifiGuard.TryLoadPendingSnapshot() is not null && ChkAutoRestoreWifi.IsChecked == true)
            {
                // Issue the reconnect but do not block shutdown waiting for association:
                // Windows completes it after we exit. Hard cap the whole restore too.
                await _wifiGuard
                    .RestorePreviousWifiAsync(reconnectWait: TimeSpan.FromSeconds(1))
                    .WaitAsync(TimeSpan.FromSeconds(4));
            }
        }
        catch
        {
            // Restore is best-effort at shutdown; never keep the window open for it.
        }
        finally
        {
            _closingConfirmed = true;
            Close();
        }
    }
}
