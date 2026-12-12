using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace XpsManager.App;

public partial class MainWindow : Window
{
    readonly MainViewModel? _vm;
    TelemetryViewModel.Lease? _telemetry;
    bool _recreating;

    public MainWindow()
    {
        InitializeComponent();
        // Build each secondary page once, on first visit. Keep its scroll position and editor state.
        AutomationTab.Checked += (_, _) => AutomationScroll.Content ??= Page(new AutomationPanel(), nameof(MainViewModel.Automation));
        MonitorTab.Checked += (_, _) => MonitorScroll.Content ??= Page(new ActivityPanel(), nameof(MainViewModel.Live));
        SettingsTab.Checked += (_, _) => SettingsScroll.Content ??= Page(new AppPanel(), nameof(MainViewModel.AppTab));
        // Render checks construct the window inside a plain Application and supply their own DataContext.
        if (Application.Current is App app)
        {
            _vm = new MainViewModel(app.Actions, app.Updates);
            DataContext = _vm;
        }
        ApplySavedBounds();
        SourceInitialized += (_, _) => PaintTitleBar();
        ThemeManager.Changed += PaintTitleBar;
        Closed += (_, _) => ThemeManager.Changed -= PaintTitleBar;
        PreviewKeyDown += OnPreviewKeyDown;
        if (_vm is null) return;

        _vm.ShowAutomationRequested += () => AutomationTab.IsChecked = true;
        _vm.InstallRequested += () => RunGuarded(InstallUpdateAsync);
        Loaded += (_, _) =>
        {
            _telemetry = _vm.Live.Acquire(detailed: MonitorTab.IsChecked == true, () => _vm.NeedsFanRead);
            RunGuarded(_vm.LoadAsync);
        };
        MonitorTab.Checked += (_, _) => _telemetry?.SetDetailed(true);
        MonitorTab.Unchecked += (_, _) => _telemetry?.SetDetailed(false);
        SettingsTab.Checked += (_, _) => RunGuarded(() => _vm.AppTab!.RefreshStartupAsync());
        Activated += (_, _) => RunGuarded(async () =>
        {
            if (!_vm.IsLoaded || _vm.IsBusy) return;
            await _vm.RefreshOnActivationAsync();
        });
        Closing += (_, e) =>
        {
            if (!_recreating && (_vm.IsWriting || _vm.Updates.Installing)) { e.Cancel = true; return; }
            SaveBounds();
        };
        Closed += (_, _) =>
        {
            _telemetry?.Dispose();
            _vm.Dispose();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _telemetry?.Pause();
                _vm.PausePolling();
            }
            else
            {
                _telemetry?.Resume();
                _vm.ResumePolling();
            }
        };
    }

    static FrameworkElement Page(FrameworkElement page, string context)
    {
        page.SetResourceReference(MarginProperty, "PageInset");
        page.SetBinding(DataContextProperty, context);
        return page;
    }

    void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5 && _vm is { CanRefresh: true } vm)
        {
            e.Handled = true;
            App.Current.Actions.Hardware.Invalidate();
            RunGuarded(vm.LoadAsync);
        }
        else if (SelectView(e.Key, Keyboard.Modifiers)) e.Handled = true;
    }

    internal bool SelectView(Key key, ModifierKeys modifiers)
    {
        if (modifiers != ModifierKeys.Control) return false;
        var tab = key switch { Key.D1 => HomeTab, Key.D2 => AutomationTab, Key.D3 => MonitorTab, Key.D4 => SettingsTab, _ => null };
        if (tab is null) return false;
        tab.IsChecked = true;
        if (IsVisible) tab.Focus();
        return true;
    }

    /// <summary>
    /// Default 600 × 720 on the primary work area, or the last size and place, clamped to the work area of the
    /// monitor the saved window sat on. A position whose title bar would land off every monitor is not restored.
    /// </summary>
    void ApplySavedBounds()
    {
        var area = SystemParameters.WorkArea;
        if (Application.Current is App && AppSettings.WindowBounds is { } saved && WorkAreaFor(saved) is { } screen)
        {
            Width = Math.Clamp(saved.Width, Math.Min(MinWidth, screen.Width), screen.Width);
            Height = Math.Clamp(saved.Height, Math.Min(MinHeight, screen.Height), screen.Height);
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = Math.Clamp(saved.Left, screen.Left, screen.Right - Width);
            Top = Math.Clamp(saved.Top, screen.Top, screen.Bottom - Height);
            return;
        }
        MinWidth = Math.Min(MinWidth, area.Width);
        MinHeight = Math.Min(MinHeight, area.Height);
        Width = Math.Min(Width, area.Width);
        Height = Math.Min(Height, area.Height);
    }

    /// <summary>The work area (in DIPs at the system DPI) of the monitor showing the saved title bar, or null.</summary>
    static Rect? WorkAreaFor(Rect saved)
    {
        // Screen reports physical pixels; SystemParameters reports DIPs. Their ratio on the primary screen is the system scale.
        var primary = System.Windows.Forms.Screen.PrimaryScreen;
        var scale = primary is { Bounds.Width: > 0 } p ? p.Bounds.Width / SystemParameters.PrimaryScreenWidth : 1.0;
        var titleBar = new System.Drawing.Point((int)((saved.Left + 40) * scale), (int)((saved.Top + 16) * scale));
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            if (!screen.Bounds.Contains(titleBar)) continue;
            var w = screen.WorkingArea;
            return new Rect(w.Left / scale, w.Top / scale, w.Width / scale, w.Height / scale);
        }
        return null;
    }

    void SaveBounds()
    {
        if (Application.Current is not App) return;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        if (bounds.Width > 0 && bounds.Height > 0) AppSettings.WindowBounds = bounds;
    }

    /// <summary>Closes without the in-progress guard, for updates.</summary>
    internal void CloseForRecreate()
    {
        _recreating = true;
        Close();
    }

    static void RunGuarded(Func<Task> action) => App.RunGuarded(action);

    void ApplyCustom_Click(object sender, RoutedEventArgs e) { if (_vm is not null) RunGuarded(_vm.WriteChargeAsync); }

    void ThermalOption_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is FrameworkElement { DataContext: OptionViewModel option })
            RunGuarded(() => _vm.SetThermalModeAsync(option.Value));
    }

    void FanOption_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is FrameworkElement { DataContext: OptionViewModel option })
            RunGuarded(() => _vm.SetFanOptionAsync(option.Value));
    }

    internal async Task InstallUpdateAsync()
    {
        if (_vm is null) return;
        if (await _vm.Updates.InstallAsync() && Application.Current is App app)
            app.ExitForUpdate();
    }

    /// <summary>Selects a tab by name, for the tray flyout's "Open XPS Manager".</summary>
    internal void ShowHome() => HomeTab.IsChecked = true;

    // Run the real Windows title bar in graphite so it reads as the top of the readout band.
    // Windows 11 only; older builds ignore these attributes.
    void PaintTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        Dwm.SetColor(hwnd, Dwm.CaptionColor, (Color)FindResource("GraphiteColor"));
        Dwm.SetColor(hwnd, Dwm.BorderColor, (Color)FindResource("GraphiteColor"));
        Dwm.SetColor(hwnd, Dwm.TextColor, (Color)FindResource("GraphiteInkColor"));
    }
}

/// <summary>Desktop Window Manager attributes for Windows 11 title bars and corners.</summary>
internal static class Dwm
{
    public const int CornerPreference = 33;
    public const int BorderColor = 34;
    public const int CaptionColor = 35;
    public const int TextColor = 36;

    public static void SetColor(IntPtr hwnd, int attribute, Color color)
    {
        var colorRef = color.R | (color.G << 8) | (color.B << 16); // COLORREF is 0x00BBGGRR
        DwmSetWindowAttribute(hwnd, attribute, ref colorRef, sizeof(int));
    }

    public static void SetRoundCorners(IntPtr hwnd)
    {
        var round = 2; // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, CornerPreference, ref round, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
