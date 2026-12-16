using System.Text.Json.Serialization;

namespace AirBridge.Windows.Models;

public enum TransferDirection
{
    Send,
    Receive
}

public enum TransferState
{
    Queued,
    Transferring,
    Completed,
    Failed,
    Cancelled
}

public sealed class PairingPayload
{
    [JsonPropertyName("v")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("ssid")]
    public string? Ssid { get; set; }

    [JsonPropertyName("pass")]
    public string? Password { get; set; }

    [JsonPropertyName("host")]
    public string Host { get; set; } = string.Empty;

    [JsonPropertyName("port")]
    public int Port { get; set; } = 57890;

    [JsonPropertyName("pin")]
    public string Pin { get; set; } = string.Empty;

    [JsonPropertyName("band")]
    public string Band { get; set; } = "Auto";

    [JsonPropertyName("device")]
    public string DeviceName { get; set; } = Environment.MachineName;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "Windows";
}

public sealed class PeerInfoResponse
{
    [JsonPropertyName("device")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("version")]
    public int Version { get; set; } = 1;

    [JsonPropertyName("band")]
    public string Band { get; set; } = "Unknown";

    [JsonPropertyName("signalQuality")]
    public int SignalQuality { get; set; }
}

public sealed class SharedFileEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = string.Empty;

    [JsonIgnore]
    public string FullPath { get; set; } = string.Empty;

    /// <summary>Background hash computation for large files; never serialized.</summary>
    [JsonIgnore]
    public Task<string>? Sha256Task { get; set; }
}

public sealed class SavedWifiSnapshot
{
    public Guid InterfaceGuid { get; set; }
    public string InterfaceDescription { get; set; } = string.Empty;
    public string PreviousProfileName { get; set; } = string.Empty;
    public string PreviousSsid { get; set; } = string.Empty;
    public string TemporaryProfileName { get; set; } = string.Empty;
    public string TemporarySsid { get; set; } = string.Empty;
    public DateTimeOffset CapturedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class WifiTelemetry
{
    public bool IsConnected { get; init; }
    public Guid InterfaceGuid { get; init; }
    public string InterfaceName { get; init; } = string.Empty;
    public string ProfileName { get; init; } = string.Empty;
    public string Ssid { get; init; } = string.Empty;
    public int SignalQuality { get; init; }
    public int EstimatedRssiDbm { get; init; }
    public int Channel { get; init; }
    public string Band { get; init; } = "Unknown";
    public uint RxRateMbps { get; init; }
    public uint TxRateMbps { get; init; }
    public bool LocationPermissionBlocked { get; init; }
    public bool IsWeakFiveGhzSignal => !LocationPermissionBlocked && Band.Contains("5 GHz", StringComparison.OrdinalIgnoreCase) && SignalQuality > 0 && SignalQuality < 45;
}

public sealed class FirewallStatus
{
    public bool InboundRuleExists { get; init; }
    public bool OutboundRuleExists { get; init; }
    public bool IsFullyConfigured => InboundRuleExists && OutboundRuleExists;
    public string ExePath { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
}

public sealed class TransferProgressEvent
{
    public string TransferId { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public TransferDirection Direction { get; init; }
    public TransferState State { get; init; }
    public long BytesTransferred { get; init; }
    public long TotalBytes { get; init; }
    public double SpeedMBps { get; init; }
    public bool Sha256Verified { get; init; }
    public string? ErrorMessage { get; init; }
}

public sealed class AppSettings
{
    public int SettingsVersion { get; set; } = 1;
    public string DeviceName { get; set; } = Environment.MachineName;
    public int ServerPort { get; set; } = 57890;
    public int ParallelStreams { get; set; } = 4;
    public int ParallelThresholdMb { get; set; } = 4;
    public bool AutoRestoreWifi { get; set; } = true;
    public bool WeakSignalAlert { get; set; } = true;
    public bool EnableDiscovery { get; set; } = true;
    public bool RequirePin { get; set; } = true;
    public string ReceiveDirectory { get; set; } = string.Empty;

    // Most recently verified phone, remembered so the connection card can re-check automatically.
    public string LastPeerHost { get; set; } = string.Empty;
    public int LastPeerPort { get; set; } = 57890;
    public string LastPeerPin { get; set; } = string.Empty;

    // Long-lived token offered to the phone so reconnects survive PIN rotation.
    public string LastPeerTrustToken { get; set; } = string.Empty;

    // Tokens this PC's server accepts from phones that paired with it before.
    public List<string> TrustedPeerTokens { get; set; } = [];

    // The token the remembered phone presents, so "Forget" can revoke it on both sides.
    public string LastPeerRemoteToken { get; set; } = string.Empty;

    // When true the measured-best turbo values are applied and the fields are locked.
    public bool AutoTune { get; set; } = true;

    // "", "dark" or "light": the user's manual palette choice. Empty follows Windows.
    public string ThemeOverride { get; set; } = string.Empty;

    // "nothing" (default red), "mono" (pure white) or "amber": accent color preset.
    public string AccentPreset { get; set; } = "nothing";

    // "Sans", "Mono" or "DotMatrix": UI font role; numeric readouts stay monospace.
    public string FontStyle { get; set; } = "Sans";

    // Dot-texture density multiplier (0.5-2.0) and global corner radius in px (2-20).
    public double DotDensityScale { get; set; } = 1.0;
    public double CornerRadius { get; set; } = 12;
}

public sealed class DiscoveryBeacon
{
    [JsonPropertyName("app")]
    public string App { get; set; } = "AirBridge";

    [JsonPropertyName("id")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("device")]
    public string DeviceName { get; set; } = string.Empty;

    [JsonPropertyName("platform")]
    public string Platform { get; set; } = "Windows";

    [JsonPropertyName("port")]
    public int Port { get; set; } = 57890;

    [JsonPropertyName("band")]
    public string Band { get; set; } = "Unknown";

    [JsonPropertyName("busy")]
    public bool IsTransferring { get; set; }

    [JsonPropertyName("requirePin")]
    public bool RequirePin { get; set; }
}

public sealed class ActiveDeviceInfo
{
    public string DeviceId { get; set; } = string.Empty;
    public string DeviceName { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; } = 57890;
    public string Band { get; set; } = "Unknown";
    public string Status { get; set; } = "Online";
    public bool RequirePin { get; set; }
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;

    public string Subtitle => $"{Platform} • {IpAddress}:{Port} • {Band}";
    public string FreshnessLabel
    {
        get
        {
            int sec = Math.Max(0, (int)(DateTimeOffset.UtcNow - LastSeenUtc).TotalSeconds);
            return sec <= 2 ? "Active now" : $"{sec}s ago";
        }
    }
}
