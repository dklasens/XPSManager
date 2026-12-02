using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace XpsManager.App;

/// <summary>
/// Light (Cobalt) or dark palette. Tokens are loaded fresh and the dark colours replace the light ones before
/// the control styles load, so every StaticResource resolves to the active palette. Windows are created after
/// <see cref="Apply"/>; the app recreates its window when the theme changes.
/// </summary>
public static class ThemeManager
{
    static readonly Uri TokensUri = new("pack://application:,,,/XpsManager;component/Themes/Tokens.xaml");
    static readonly Uri ControlsUri = new("pack://application:,,,/XpsManager;component/Themes/Controls.xaml");

    // Dark palette (sRGB). Contrast against Paper #11151B: Ink 15.6, Ink2 11.9, Muted 6.6, Accent text on AccentInk 7.4.
    // The graphite band and the XPS mark keep their colours: the band is already the dark beat.
    static readonly (string Key, string Hex)[] Dark =
    [
        ("Paper", "#11151B"),
        ("Paper2", "#1A2028"),
        ("Paper3", "#232A33"),
        ("Rule", "#272D36"),
        ("Rule2", "#3C444F"),
        ("Neutral", "#7C8591"),
        ("Muted", "#9AA3AE"),
        ("Ink2", "#CED4DC"),
        ("Ink", "#EEF1F5"),
        ("Accent", "#5AA2FF"),
        ("AccentHover", "#74B1FF"),
        ("AccentPressed", "#8DBFFF"),
        ("AccentInk", "#0B1017"),
        ("Graphite", "#07090D"),
        ("GraphiteRule", "#232830"),
        ("Error", "#FF7A7A"),
        ("Warn", "#E9AE57"),
    ];

    public static bool IsDark { get; private set; }

    public static bool SystemUsesDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return false; }
    }

    public static bool ResolveDark(ThemePreference preference) => preference switch
    {
        ThemePreference.Dark => true,
        ThemePreference.Light => false,
        _ => SystemUsesDark()
    };

    public static void Apply(Application app, bool dark)
    {
        IsDark = dark;
        var tokens = new ResourceDictionary { Source = TokensUri };
        if (dark)
        {
            foreach (var (key, hex) in Dark)
            {
                var color = (Color)ColorConverter.ConvertFromString(hex);
                tokens[key + "Color"] = color;
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                tokens[key] = brush;
            }
        }
        var merged = app.Resources.MergedDictionaries;
        merged.Clear();
        merged.Add(tokens);
        merged.Add(new ResourceDictionary { Source = ControlsUri });
    }
}
