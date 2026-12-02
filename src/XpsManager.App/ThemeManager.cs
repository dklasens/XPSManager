using System.Windows;
using Microsoft.Win32;

namespace XpsManager.App;

/// <summary>
/// Light (Cobalt) or dark palette. The application resources hold three dictionaries: the palette (first), the
/// theme-independent tokens and the control styles. Every brush is referenced with DynamicResource, so switching
/// theme only replaces the palette: open windows keep their tab, scroll position and focus.
/// </summary>
public static class ThemeManager
{
    static readonly Uri LightUri = new("pack://application:,,,/XpsManager;component/Themes/Palette.Light.xaml");
    static readonly Uri DarkUri = new("pack://application:,,,/XpsManager;component/Themes/Palette.Dark.xaml");
    static readonly Uri TokensUri = new("pack://application:,,,/XpsManager;component/Themes/Tokens.xaml");
    static readonly Uri ControlsUri = new("pack://application:,,,/XpsManager;component/Themes/Controls.xaml");

    public static bool IsDark { get; private set; }

    /// <summary>Raised after the palette changes, for elements that paint colours themselves (curve editor, title bar, tray).</summary>
    public static event Action? Changed;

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
        var palette = new ResourceDictionary { Source = dark ? DarkUri : LightUri };
        var merged = app.Resources.MergedDictionaries;
        if (merged.Count == 3)
        {
            merged[0] = palette;
        }
        else
        {
            merged.Clear();
            merged.Add(palette);
            merged.Add(new ResourceDictionary { Source = TokensUri });
            merged.Add(new ResourceDictionary { Source = ControlsUri });
        }
        var changed = IsDark != dark;
        IsDark = dark;
        if (changed) Changed?.Invoke();
    }
}
