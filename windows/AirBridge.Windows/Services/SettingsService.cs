using System.IO;
using System.Text.Json;
using AirBridge.Windows.Models;

namespace AirBridge.Windows.Services;

public sealed class SettingsService
{
    private readonly string _settingsPath;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public SettingsService(string? directory = null)
    {
        string dir = directory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AirBridge");
        Directory.CreateDirectory(dir);
        _settingsPath = Path.Combine(dir, "settings.json");
    }

    public AppSettings Load()
    {
        string defaultReceive = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "AirBridge");

        if (!File.Exists(_settingsPath))
        {
            return new AppSettings { SettingsVersion = 2, ReceiveDirectory = defaultReceive };
        }

        try
        {
            var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_settingsPath)) ?? new AppSettings();
            if (string.IsNullOrWhiteSpace(loaded.DeviceName)) loaded.DeviceName = Environment.MachineName;
            if (loaded.ServerPort is < 1024 or > 65535) loaded.ServerPort = 57890;
            if (loaded.ParallelStreams is < 1 or > 8) loaded.ParallelStreams = 4;
            if (loaded.ParallelThresholdMb is < 1 or > 128) loaded.ParallelThresholdMb = 4;
            if (string.IsNullOrWhiteSpace(loaded.ReceiveDirectory)) loaded.ReceiveDirectory = defaultReceive;
            loaded.LastPeerHost = loaded.LastPeerHost?.Trim() ?? string.Empty;
            if (loaded.LastPeerPort is < 1 or > 65535) loaded.LastPeerPort = 57890;
            loaded.LastPeerTrustToken = loaded.LastPeerTrustToken?.Trim() ?? string.Empty;
            loaded.TrustedPeerTokens = (loaded.TrustedPeerTokens ?? [])
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .Distinct(StringComparer.Ordinal)
                .TakeLast(16)
                .ToList();

            // Auto-tune always wins: the measured-best turbo configuration is applied.
            if (loaded.AutoTune)
            {
                loaded.ParallelStreams = 4;
                loaded.ParallelThresholdMb = 4;
            }
            if (loaded.SettingsVersion < 2)
            {
                // Never silently weaken security during migration. If the legacy file
                // omitted RequirePin, the AppSettings default (true) applies.
                if (loaded.ParallelThresholdMb == 8) loaded.ParallelThresholdMb = 4;
                loaded.SettingsVersion = 2;
                Save(loaded);
            }
            return loaded;
        }
        catch
        {
            return new AppSettings { SettingsVersion = 2, ReceiveDirectory = defaultReceive };
        }
    }

    public void Save(AppSettings settings)
    {
        settings.SettingsVersion = 2;
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(_settingsPath, json);
    }
}
