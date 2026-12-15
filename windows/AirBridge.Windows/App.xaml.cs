using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace AirBridge.Windows;

public partial class App : Application
{
    /// <summary>Raised after the light/dark palette has been swapped.</summary>
    public static event Action? ThemeChanged;

    private ResourceDictionary? _themeDictionary;
    private ResourceDictionary? _accentDictionary;
    private bool _currentDark;

    /// <summary>"nothing", "mono" or "amber" - the active accent preset.</summary>
    public string AccentPreset { get; private set; } = "nothing";

    /// <summary>Applies an accent preset on top of the current palette ("nothing" keeps the default).</summary>
    public static void RequestAccent(string preset)
    {
        if (Current is not App app) return;
        app.ApplyAccent(preset);
    }

    private void ApplyAccent(string preset)
    {
        AccentPreset = preset is "mono" or "amber" ? preset : "nothing";
        if (_accentDictionary != null)
        {
            Resources.MergedDictionaries.Remove(_accentDictionary);
            _accentDictionary = null;
        }
        if (AccentPreset == "nothing") return;

        // Mono is white on the dark canvas but black on the light canvas, otherwise
        // the accent disappears into the surface it sits on.
        var accent = AccentPreset switch
        {
            "amber" => Color.FromRgb(0xF5, 0xA6, 0x23),
            _ => _currentDark ? Colors.White : Color.FromRgb(0x0A, 0x0A, 0x0A)
        };
        var dict = new ResourceDictionary
        {
            ["AccentBlue"] = new SolidColorBrush(accent),
            ["SwitchOn"] = new SolidColorBrush(accent)
        };
        // Added after the palette so it wins, and left in place across light/dark swaps.
        Resources.MergedDictionaries.Add(dict);
        _accentDictionary = dict;
    }

    /// <summary>True when the user's saved choice overrides the Windows setting.</summary>
    public bool HasManualTheme => ThemeOverride.Length > 0;

    /// <summary>"", "dark" or "light" — mirrors AppSettings.ThemeOverride.</summary>
    public string ThemeOverride { get; private set; } = string.Empty;

    /// <summary>Applies an explicit palette ("", "dark" or "light") without saving it.</summary>
    public static void RequestThemeOverride(string themeOverride)
    {
        if (Current is not App app) return;
        app.ThemeOverride = themeOverride is "dark" or "light" ? themeOverride : string.Empty;
        app.ApplyTheme(app.ThemeOverride.Length > 0 ? app.ThemeOverride == "dark" : IsSystemDark());
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Pick the palette before the main window is created: the saved manual choice
        // wins, otherwise follow Windows.
        var saved = new Services.SettingsService().Load();
        ThemeOverride = saved.ThemeOverride is "dark" or "light" ? saved.ThemeOverride : string.Empty;
        ApplyTheme(ThemeOverride.Length > 0 ? ThemeOverride == "dark" : IsSystemDark());
        ApplyAccent(saved.AccentPreset);
        base.OnStartup(e);

        // Follow the system when the user flips light/dark mode while the app is open.
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        Exit += (_, _) => SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (HasManualTheme) return;
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Dispatcher.Invoke(() => ApplyTheme(IsSystemDark()));
        }
    }

    private static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }

    private void ApplyTheme(bool dark)
    {
        _currentDark = dark;
        var dict = new ResourceDictionary
        {
            Source = new Uri(dark ? "Themes/Dark.xaml" : "Themes/Light.xaml", UriKind.Relative)
        };
        var merged = Resources.MergedDictionaries;
        if (_themeDictionary != null)
        {
            merged.Remove(_themeDictionary);
        }
        merged.Insert(0, dict);
        _themeDictionary = dict;

        // Mono flips between white and black per palette, so re-resolve after a swap.
        if (AccentPreset != "nothing") ApplyAccent(AccentPreset);

        ThemeChanged?.Invoke();
    }
}
