using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AirBridge.Windows.Models;

namespace AirBridge.Windows.Services;

public sealed class DeviceDiscoveryService : IDisposable
{
    public const int DiscoveryPort = 57891;
    private const int MaxTrackedDevices = 128;
    private const int MinBeaconIntervalMs = 500;
    private static readonly TimeSpan StaleThreshold = TimeSpan.FromSeconds(10);

    private readonly string _selfId = Guid.NewGuid().ToString("N")[..12];
    private readonly ConcurrentDictionary<string, ActiveDeviceInfo> _devices = new();
    private readonly ConcurrentDictionary<string, long> _lastBeaconTicks = new();
    private readonly Func<DiscoveryBeacon> _beaconFactory;
    private readonly Func<IEnumerable<string>>? _extraTargetIpsProvider;
    private UdpClient? _udp;
    private CancellationTokenSource? _cts;

    public bool IsEnabled { get; set; } = true;
    public event Action<IReadOnlyList<ActiveDeviceInfo>>? DevicesChanged;

    public DeviceDiscoveryService(Func<DiscoveryBeacon> beaconFactory, Func<IEnumerable<string>>? extraTargetIpsProvider = null)
    {
        _beaconFactory = beaconFactory;
        _extraTargetIpsProvider = extraTargetIpsProvider;
    }

    public void Start()
    {
        Stop();
        _cts = new CancellationTokenSource();
        try
        {
            _udp = new UdpClient();
            _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            _udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            _udp.EnableBroadcast = true;

            _ = ListenLoopAsync(_cts.Token);
            _ = BroadcastLoopAsync(_cts.Token);
            _ = PruneLoopAsync(_cts.Token);
        }
        catch
        {
            // Port bind failure should never block main transfer server
        }
    }

    public void Stop()
    {
        _cts?.Cancel();
        try { _udp?.Close(); } catch { }
        _udp?.Dispose();
        _udp = null;
        _cts?.Dispose();
        _cts = null;
    }

    public IReadOnlyList<ActiveDeviceInfo> GetActiveDevices()
    {
        PruneStale();
        return _devices.Values
            .OrderByDescending(d => d.LastSeenUtc)
            .ToArray();
    }

    private static string NormalizeIp(string ip)
    {
        string trimmed = ip.Trim();
        return trimmed.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)
            ? trimmed["::ffff:".Length..]
            : trimmed;
    }

    public void RegisterPeerActivity(string ipAddress, string deviceName, string platform, int port, string band, string status = "Connected")
    {
        if (string.IsNullOrWhiteSpace(ipAddress)) return;
        string key = NormalizeIp(ipAddress);
        if (key == "127.0.0.1" || key == "::1") return;
        if (!TransferServerService.IsAllowedRemoteAddress(key)) return;
        if (port is <= 0 or > 65535) return;
        if (!_devices.ContainsKey(key) && _devices.Count >= MaxTrackedDevices) return;
        deviceName = SanitizeLabel(deviceName, 80, key);
        platform = SanitizeLabel(platform, 32, "Device");
        band = SanitizeLabel(band, 24, "Wi-Fi");
        _devices.AddOrUpdate(
            key,
            _ => new ActiveDeviceInfo
            {
                DeviceId = key,
                DeviceName = string.IsNullOrWhiteSpace(deviceName) ? key : deviceName,
                Platform = string.IsNullOrWhiteSpace(platform) ? "Device" : platform,
                IpAddress = key,
                Port = port,
                Band = string.IsNullOrWhiteSpace(band) ? "Wi-Fi" : band,
                Status = status,
                LastSeenUtc = DateTimeOffset.UtcNow
            },
            (_, existing) =>
            {
                if (!string.IsNullOrWhiteSpace(deviceName)) existing.DeviceName = deviceName;
                if (!string.IsNullOrWhiteSpace(platform)) existing.Platform = platform;
                if (port > 0) existing.Port = port;
                if (!string.IsNullOrWhiteSpace(band) && band != "Unknown") existing.Band = band;
                existing.Status = status;
                existing.LastSeenUtc = DateTimeOffset.UtcNow;
                return existing;
            });
        NotifyChanged();
    }

    public bool TryProcessBeaconJson(string json, string senderIp)
    {
        try
        {
            var beacon = JsonSerializer.Deserialize<DiscoveryBeacon>(json);
            if (beacon is null || !string.Equals(beacon.App, "AirBridge", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (string.Equals(beacon.DeviceId, _selfId, StringComparison.Ordinal))
            {
                return false;
            }

            string key = NormalizeIp(senderIp);
            if (string.IsNullOrEmpty(key) || key is "127.0.0.1" or "::1")
            {
                return false;
            }
            // Discovery is LAN-only; ignore beacons relayed from outside the local network.
            if (!TransferServerService.IsAllowedRemoteAddress(key))
            {
                return false;
            }
            if (beacon.Port is <= 0 or > 65535)
            {
                return false;
            }

            long now = Environment.TickCount64;
            if (_lastBeaconTicks.TryGetValue(key, out long last) && now - last < MinBeaconIntervalMs)
            {
                // Rate-limit churn from a single source (legitimate beacons arrive every 2 s).
                return false;
            }
            _lastBeaconTicks[key] = now;

            if (!_devices.ContainsKey(key) && _devices.Count >= MaxTrackedDevices)
            {
                return false;
            }

            string deviceName = SanitizeLabel(beacon.DeviceName, 80, key);
            string platform = SanitizeLabel(beacon.Platform, 32, "Device");
            string band = SanitizeLabel(beacon.Band, 24, "Wi-Fi");
            string deviceId = SanitizeLabel(beacon.DeviceId, 64, key);

            _devices.AddOrUpdate(
                key,
                _ => new ActiveDeviceInfo
                {
                    DeviceId = deviceId,
                    DeviceName = deviceName,
                    Platform = platform,
                    IpAddress = key,
                    Port = beacon.Port,
                    Band = band,
                    RequirePin = beacon.RequirePin,
                    Status = beacon.IsTransferring ? "Transferring" : "Online",
                    LastSeenUtc = DateTimeOffset.UtcNow
                },
                (_, existing) =>
                {
                    if (!string.IsNullOrWhiteSpace(beacon.DeviceId)) existing.DeviceId = deviceId;
                    if (!string.IsNullOrWhiteSpace(beacon.DeviceName)) existing.DeviceName = deviceName;
                    if (!string.IsNullOrWhiteSpace(beacon.Platform)) existing.Platform = platform;
                    if (beacon.Port > 0) existing.Port = beacon.Port;
                    if (!string.IsNullOrWhiteSpace(beacon.Band) && beacon.Band != "Unknown") existing.Band = band;
                    existing.RequirePin = beacon.RequirePin;
                    existing.Status = beacon.IsTransferring
                        ? "Transferring"
                        : (existing.Status == "Paired" ? "Paired" : "Online");
                    existing.LastSeenUtc = DateTimeOffset.UtcNow;
                    return existing;
                });
            NotifyChanged();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string SanitizeLabel(string? value, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (char c in value)
        {
            if (sb.Length >= maxLength) break;
            if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.Length == 0 ? fallback : sb.ToString().Trim();
    }

    private async Task ListenLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp is not null)
        {
            try
            {
                var res = await _udp.ReceiveAsync(ct);
                if (!IsEnabled) continue;
                string json = Encoding.UTF8.GetString(res.Buffer);
                TryProcessBeaconJson(json, res.RemoteEndPoint.Address.ToString());
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private async Task BroadcastLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _udp is not null)
        {
            try
            {
                if (IsEnabled)
                {
                    var beacon = _beaconFactory();
                    beacon.DeviceId = _selfId;
                    byte[] payload = JsonSerializer.SerializeToUtf8Bytes(beacon);

                    foreach (var target in GetBroadcastTargets())
                    {
                        try
                        {
                            await _udp.SendAsync(payload, target, ct);
                        }
                        catch
                        {
                        }
                    }

                    if (_extraTargetIpsProvider is not null)
                    {
                        foreach (string extraIp in _extraTargetIpsProvider())
                        {
                            if (IPAddress.TryParse(extraIp, out var addr))
                            {
                                try
                                {
                                    await _udp.SendAsync(payload, new IPEndPoint(addr, DiscoveryPort), ct);
                                }
                                catch
                                {
                                }
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
            }

            try { await Task.Delay(2000, ct); } catch { break; }
        }
    }

    private async Task PruneLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(3000, ct); } catch { break; }
            if (PruneStale())
            {
                NotifyChanged();
            }
        }
    }

    private bool PruneStale()
    {
        bool removed = false;
        var cutoff = DateTimeOffset.UtcNow - StaleThreshold;
        foreach (var kv in _devices)
        {
            if (kv.Value.LastSeenUtc < cutoff && _devices.TryRemove(kv.Key, out _))
            {
                removed = true;
            }
        }
        return removed;
    }

    private void NotifyChanged()
    {
        DevicesChanged?.Invoke(GetActiveDevices());
    }

    private static List<IPEndPoint> GetBroadcastTargets()
    {
        var targets = new List<IPEndPoint>
        {
            new(IPAddress.Broadcast, DiscoveryPort)
        };

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                    byte[] ip = ua.Address.GetAddressBytes();
                    byte[] mask = ua.IPv4Mask.GetAddressBytes();
                    byte[] bcast = new byte[4];
                    for (int i = 0; i < 4; i++)
                    {
                        bcast[i] = (byte)(ip[i] | ~mask[i]);
                    }
                    targets.Add(new IPEndPoint(new IPAddress(bcast), DiscoveryPort));
                }
            }
        }
        catch
        {
        }

        return targets;
    }

    public void Dispose() => Stop();
}
