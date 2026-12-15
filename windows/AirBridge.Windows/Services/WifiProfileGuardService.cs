using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.Json;
using AirBridge.Windows.Models;
using AirBridge.Windows.Native;

namespace AirBridge.Windows.Services;

public sealed class WifiProfileGuardService
{
    private readonly string _snapshotPath;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public WifiProfileGuardService(string? snapshotDirectory = null)
    {
        var dir = snapshotDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AirBridge");
        Directory.CreateDirectory(dir);
        _snapshotPath = Path.Combine(dir, "wifi_snapshot.json");
    }

    public SavedWifiSnapshot? TryLoadPendingSnapshot()
    {
        if (!File.Exists(_snapshotPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(_snapshotPath);
            return JsonSerializer.Deserialize<SavedWifiSnapshot>(json);
        }
        catch
        {
            return null;
        }
    }

    public void SaveSnapshot(SavedWifiSnapshot snapshot)
    {
        var json = JsonSerializer.Serialize(snapshot, JsonOptions);
        File.WriteAllText(_snapshotPath, json);
    }

    public void ClearSnapshot()
    {
        if (File.Exists(_snapshotPath))
        {
            File.Delete(_snapshotPath);
        }
    }

    public WifiTelemetry GetCurrentTelemetry()
    {
        IntPtr handle = IntPtr.Zero;
        IntPtr ifaceListPtr = IntPtr.Zero;

        try
        {
            var openResult = WlanNative.WlanOpenHandle(WlanNative.WlanClientVersionVista, IntPtr.Zero, out _, out handle);
            if (openResult != WlanNative.ErrorSuccess)
            {
                return new WifiTelemetry { IsConnected = false, Band = "Unavailable" };
            }

            if (WlanNative.WlanEnumInterfaces(handle, IntPtr.Zero, out ifaceListPtr) != WlanNative.ErrorSuccess || ifaceListPtr == IntPtr.Zero)
            {
                return new WifiTelemetry { IsConnected = false, Band = "No Wi-Fi Adapter" };
            }

            int count = Marshal.ReadInt32(ifaceListPtr);
            if (count <= 0)
            {
                return new WifiTelemetry { IsConnected = false, Band = "No Wi-Fi Adapter" };
            }

            IntPtr currentPtr = IntPtr.Add(ifaceListPtr, 8);
            int structSize = Marshal.SizeOf<WlanNative.WlanInterfaceInfo>();

            WlanNative.WlanInterfaceInfo? connectedIface = null;
            WlanNative.WlanInterfaceInfo? firstIface = null;

            for (int i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WlanNative.WlanInterfaceInfo>(currentPtr);
                firstIface ??= info;
                if (info.isState == WlanNative.WlanInterfaceState.Connected)
                {
                    connectedIface = info;
                    break;
                }
                currentPtr = IntPtr.Add(currentPtr, structSize);
            }

            var target = connectedIface ?? firstIface!.Value;
            if (target.isState != WlanNative.WlanInterfaceState.Connected)
            {
                return new WifiTelemetry
                {
                    IsConnected = false,
                    InterfaceGuid = target.InterfaceGuid,
                    InterfaceName = target.strInterfaceDescription,
                    Band = "Disconnected"
                };
            }

            var guid = target.InterfaceGuid;
            string profileName = string.Empty;
            string ssid = string.Empty;
            int quality = 0;
            uint rxMbps = 0;
            uint txMbps = 0;
            bool locationBlocked = false;

            uint connRes = WlanNative.WlanQueryInterface(
                handle,
                ref guid,
                WlanNative.WlanIntfOpcodeCurrentConnection,
                IntPtr.Zero,
                out _,
                out IntPtr connPtr,
                out _);

            if (connRes == WlanNative.ErrorSuccess && connPtr != IntPtr.Zero)
            {
                try
                {
                    var attrs = Marshal.PtrToStructure<WlanNative.WlanConnectionAttributes>(connPtr);
                    profileName = attrs.strProfileName ?? string.Empty;
                    int ssidLen = (int)Math.Min(32, attrs.wlanAssociationAttributes.dot11Ssid.uSSIDLength);
                    if (ssidLen > 0 && attrs.wlanAssociationAttributes.dot11Ssid.ucSSID is not null)
                    {
                        ssid = Encoding.UTF8.GetString(attrs.wlanAssociationAttributes.dot11Ssid.ucSSID, 0, ssidLen);
                    }
                    quality = (int)attrs.wlanAssociationAttributes.wlanSignalQuality;
                    rxMbps = attrs.wlanAssociationAttributes.ulRxRate / 1000;
                    txMbps = attrs.wlanAssociationAttributes.ulTxRate / 1000;
                }
                finally
                {
                    WlanNative.WlanFreeMemory(connPtr);
                }
            }
            else if (connRes == 5) // ERROR_ACCESS_DENIED (Windows 11 Location privacy blocks WLAN SSID/RSSI)
            {
                locationBlocked = true;
                ssid = TryGetConnectedWifiNetworkName();
                profileName = ssid;
                uint speedMbps = GetActiveWifiLinkSpeedMbps();
                rxMbps = speedMbps;
                txMbps = speedMbps;
            }

            int channel = 0;
            if (WlanNative.WlanQueryInterface(
                    handle,
                    ref guid,
                    WlanNative.WlanIntfOpcodeChannelNumber,
                    IntPtr.Zero,
                    out _,
                    out IntPtr chanPtr,
                    out _) == WlanNative.ErrorSuccess && chanPtr != IntPtr.Zero)
            {
                try
                {
                    channel = Marshal.ReadInt32(chanPtr);
                }
                finally
                {
                    WlanNative.WlanFreeMemory(chanPtr);
                }
            }

            return new WifiTelemetry
            {
                IsConnected = true,
                InterfaceGuid = guid,
                InterfaceName = target.strInterfaceDescription,
                ProfileName = profileName,
                Ssid = ssid,
                SignalQuality = quality,
                EstimatedRssiDbm = quality > 0 ? (quality / 2) - 100 : 0,
                Channel = channel,
                Band = ClassifyBandFromChannel(channel),
                RxRateMbps = rxMbps,
                TxRateMbps = txMbps,
                LocationPermissionBlocked = locationBlocked
            };
        }
        finally
        {
            if (ifaceListPtr != IntPtr.Zero)
            {
                WlanNative.WlanFreeMemory(ifaceListPtr);
            }
            if (handle != IntPtr.Zero)
            {
                WlanNative.WlanCloseHandle(handle, IntPtr.Zero);
            }
        }
    }

    public static string ClassifyBandFromChannel(int channel)
    {
        if (channel >= 1 && channel <= 14)
        {
            return "2.4 GHz";
        }
        if (channel >= 32 && channel <= 177)
        {
            return "5 GHz";
        }
        return channel > 0 ? $"Ch {channel}" : "Unknown";
    }

    public static string TryGetConnectedWifiNetworkName()
    {
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"));
            if (type is null) return string.Empty;
            dynamic? nlm = Activator.CreateInstance(type);
            if (nlm is null) return string.Empty;
            try
            {
                // NLM_ENUM_NETWORK_CONNECTED = 1
                foreach (dynamic net in nlm.GetNetworks(1))
                {
                    string name = (string)net.GetName();
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        return name;
                    }
                }
            }
            finally
            {
                if (Marshal.IsComObject(nlm)) Marshal.ReleaseComObject(nlm);
            }
        }
        catch
        {
            // Ignore COM failures
        }
        return string.Empty;
    }

    public static uint GetActiveWifiLinkSpeedMbps()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus == OperationalStatus.Up &&
                    ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                    ni.Speed > 0)
                {
                    return (uint)(ni.Speed / 1_000_000);
                }
            }
        }
        catch
        {
        }
        return 0;
    }

    public static string? GetActiveWifiGatewayIp()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType != NetworkInterfaceType.Wireless80211)
                {
                    continue;
                }
                foreach (var gw in ni.GetIPProperties().GatewayAddresses)
                {
                    if (gw.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        return gw.Address.ToString();
                    }
                }
            }
        }
        catch
        {
        }
        return null;
    }

    public static string BuildWpa2ProfileXml(string profileName, string ssid, string password)
    {
        string escapedProfile = SecurityElement.Escape(profileName) ?? profileName;
        string escapedSsid = SecurityElement.Escape(ssid) ?? ssid;
        string escapedPass = SecurityElement.Escape(password) ?? password;
        string hexSsid = Convert.ToHexString(Encoding.UTF8.GetBytes(ssid));

        if (string.IsNullOrEmpty(password))
        {
            return $@"<?xml version=""1.0""?>
<WLANProfile xmlns=""http://www.microsoft.com/networking/WLAN/profile/v1"">
  <name>{escapedProfile}</name>
  <SSIDConfig>
    <SSID>
      <hex>{hexSsid}</hex>
      <name>{escapedSsid}</name>
    </SSID>
  </SSIDConfig>
  <connectionType>ESS</connectionType>
  <connectionMode>manual</connectionMode>
  <MSM>
    <security>
      <authEncryption>
        <authentication>open</authentication>
        <encryption>none</encryption>
        <useOneX>false</useOneX>
      </authEncryption>
    </security>
  </MSM>
</WLANProfile>";
        }

        return $@"<?xml version=""1.0""?>
<WLANProfile xmlns=""http://www.microsoft.com/networking/WLAN/profile/v1"">
  <name>{escapedProfile}</name>
  <SSIDConfig>
    <SSID>
      <hex>{hexSsid}</hex>
      <name>{escapedSsid}</name>
    </SSID>
  </SSIDConfig>
  <connectionType>ESS</connectionType>
  <connectionMode>manual</connectionMode>
  <MSM>
    <security>
      <authEncryption>
        <authentication>WPA2PSK</authentication>
        <encryption>AES</encryption>
        <useOneX>false</useOneX>
      </authEncryption>
      <sharedKey>
        <keyType>passPhrase</keyType>
        <protected>false</protected>
        <keyMaterial>{escapedPass}</keyMaterial>
      </sharedKey>
    </security>
  </MSM>
</WLANProfile>";
    }

    public async Task<SavedWifiSnapshot> ConnectToTemporaryHotspotAsync(string ssid, string password, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(ssid))
        {
            throw new ArgumentException("Hotspot SSID is required.", nameof(ssid));
        }

        var current = GetCurrentTelemetry();
        if (current.InterfaceGuid == Guid.Empty)
        {
            throw new InvalidOperationException("No active Windows Wi-Fi adapter was found.");
        }

        // Preserve any original non-temporary profile if a snapshot wasn't already active
        var existing = TryLoadPendingSnapshot();
        string tempProfileName = $"AirBridge_Temp_{SanitizeProfileSuffix(ssid)}";

        var snapshot = existing is not null && !string.IsNullOrWhiteSpace(existing.PreviousProfileName)
            ? new SavedWifiSnapshot
            {
                InterfaceGuid = current.InterfaceGuid,
                InterfaceDescription = current.InterfaceName,
                PreviousProfileName = existing.PreviousProfileName,
                PreviousSsid = existing.PreviousSsid,
                TemporaryProfileName = tempProfileName,
                TemporarySsid = ssid,
                CapturedAtUtc = existing.CapturedAtUtc
            }
            : new SavedWifiSnapshot
            {
                InterfaceGuid = current.InterfaceGuid,
                InterfaceDescription = current.InterfaceName,
                PreviousProfileName = current.IsConnected ? current.ProfileName : string.Empty,
                PreviousSsid = current.IsConnected ? current.Ssid : string.Empty,
                TemporaryProfileName = tempProfileName,
                TemporarySsid = ssid,
                CapturedAtUtc = DateTimeOffset.UtcNow
            };

        SaveSnapshot(snapshot);

        string profileXml = BuildWpa2ProfileXml(tempProfileName, ssid, password);
        ConnectWithProfileXml(current.InterfaceGuid, tempProfileName, profileXml);

        // Wait up to 15 seconds for Wi-Fi association + IP assignment
        for (int attempt = 0; attempt < 30; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(500, ct);
            var status = GetCurrentTelemetry();
            if (status.IsConnected && string.Equals(status.Ssid, ssid, StringComparison.Ordinal))
            {
                await Task.Delay(1200, ct); // allow DHCP lease on hotspot subnet
                return snapshot;
            }
        }

        throw new TimeoutException($"Timed out connecting Windows Wi-Fi to hotspot '{ssid}'. Verify hotspot is active and password is correct.");
    }

    public async Task<string> RestorePreviousWifiAsync(CancellationToken ct = default, TimeSpan? reconnectWait = null)
    {
        var snapshot = TryLoadPendingSnapshot();
        if (snapshot is null)
        {
            return "No saved Wi-Fi profile to restore.";
        }

        var guid = snapshot.InterfaceGuid;
        if (guid == Guid.Empty)
        {
            guid = GetCurrentTelemetry().InterfaceGuid;
        }

        if (guid == Guid.Empty)
        {
            ClearSnapshot();
            return "Wi-Fi adapter unavailable; cleared stale snapshot.";
        }

        DisconnectInterface(guid);
        await Task.Delay(400, ct);

        if (!string.IsNullOrWhiteSpace(snapshot.TemporaryProfileName))
        {
            DeleteProfile(guid, snapshot.TemporaryProfileName);
        }

        string outcome;
        if (!string.IsNullOrWhiteSpace(snapshot.PreviousProfileName))
        {
            ConnectExistingProfile(guid, snapshot.PreviousProfileName);
            // Windows keeps negotiating after this method returns, so callers that are
            // shutting down can pass a short wait instead of blocking for the full one.
            TimeSpan wait = reconnectWait ?? TimeSpan.FromSeconds(10);
            int iterations = Math.Clamp((int)Math.Ceiling(wait.TotalMilliseconds / 500), 0, 20);
            bool reconnected = false;
            for (int i = 0; i < iterations; i++)
            {
                await Task.Delay(500, ct);
                var telemetry = GetCurrentTelemetry();
                if (telemetry.IsConnected &&
                    string.Equals(telemetry.ProfileName, snapshot.PreviousProfileName, StringComparison.Ordinal))
                {
                    reconnected = true;
                    break;
                }
            }

            outcome = reconnected
                ? $"Restored previous Wi-Fi: {snapshot.PreviousSsid}"
                : $"Triggered reconnect to '{snapshot.PreviousProfileName}' (still negotiating).";
        }
        else
        {
            outcome = "Disconnected from temporary hotspot (no previous Wi-Fi was connected).";
        }

        ClearSnapshot();
        return outcome;
    }

    private static string SanitizeProfileSuffix(string ssid)
    {
        var sb = new StringBuilder(ssid.Length);
        foreach (char c in ssid)
        {
            if (char.IsLetterOrDigit(c) || c == '_' || c == '-')
            {
                sb.Append(c);
            }
        }
        return sb.Length > 0 ? sb.ToString()[..Math.Min(sb.Length, 24)] : "Hotspot";
    }

    private static void ConnectWithProfileXml(Guid interfaceGuid, string profileName, string profileXml)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            uint res = WlanNative.WlanOpenHandle(WlanNative.WlanClientVersionVista, IntPtr.Zero, out _, out handle);
            if (res != WlanNative.ErrorSuccess)
            {
                throw new InvalidOperationException($"WlanOpenHandle failed with code {res}.");
            }

            res = WlanNative.WlanSetProfile(
                handle,
                ref interfaceGuid,
                WlanNative.WlanProfileUser,
                profileXml,
                null,
                true,
                IntPtr.Zero,
                out uint reasonCode);

            if (res != WlanNative.ErrorSuccess)
            {
                throw new InvalidOperationException($"WlanSetProfile failed (error {res}, reason {reasonCode}).");
            }

            var connParams = new WlanNative.WlanConnectionParameters
            {
                wlanConnectionMode = WlanNative.WlanConnectionMode.Profile,
                strProfile = profileName,
                pDot11Ssid = IntPtr.Zero,
                pDesiredBssidList = IntPtr.Zero,
                dot11BssType = WlanNative.Dot11BssType.Infrastructure,
                dwFlags = 0
            };

            res = WlanNative.WlanConnect(handle, ref interfaceGuid, ref connParams, IntPtr.Zero);
            if (res != WlanNative.ErrorSuccess)
            {
                throw new InvalidOperationException($"WlanConnect failed with error {res}.");
            }
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                WlanNative.WlanCloseHandle(handle, IntPtr.Zero);
            }
        }
    }

    private static void ConnectExistingProfile(Guid interfaceGuid, string profileName)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            if (WlanNative.WlanOpenHandle(WlanNative.WlanClientVersionVista, IntPtr.Zero, out _, out handle) != WlanNative.ErrorSuccess)
            {
                return;
            }

            var connParams = new WlanNative.WlanConnectionParameters
            {
                wlanConnectionMode = WlanNative.WlanConnectionMode.Profile,
                strProfile = profileName,
                pDot11Ssid = IntPtr.Zero,
                pDesiredBssidList = IntPtr.Zero,
                dot11BssType = WlanNative.Dot11BssType.Infrastructure,
                dwFlags = 0
            };

            WlanNative.WlanConnect(handle, ref interfaceGuid, ref connParams, IntPtr.Zero);
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                WlanNative.WlanCloseHandle(handle, IntPtr.Zero);
            }
        }
    }

    private static void DisconnectInterface(Guid interfaceGuid)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            if (WlanNative.WlanOpenHandle(WlanNative.WlanClientVersionVista, IntPtr.Zero, out _, out handle) == WlanNative.ErrorSuccess)
            {
                WlanNative.WlanDisconnect(handle, ref interfaceGuid, IntPtr.Zero);
            }
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                WlanNative.WlanCloseHandle(handle, IntPtr.Zero);
            }
        }
    }

    private static void DeleteProfile(Guid interfaceGuid, string profileName)
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            if (WlanNative.WlanOpenHandle(WlanNative.WlanClientVersionVista, IntPtr.Zero, out _, out handle) == WlanNative.ErrorSuccess)
            {
                WlanNative.WlanDeleteProfile(handle, ref interfaceGuid, profileName, IntPtr.Zero);
            }
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                WlanNative.WlanCloseHandle(handle, IntPtr.Zero);
            }
        }
    }
}
