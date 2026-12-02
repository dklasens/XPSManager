using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// The tray flyout for the common visit: open, set one thing, close. It runs the same MainViewModel as Home, so the
/// window and the flyout never disagree, and every choice writes when it is picked. Closes when it loses focus or on Esc.
/// </summary>
public partial class QuickPanel : Window
{
    readonly MainViewModel? _vm;
    TelemetryViewModel.Lease? _telemetry;
    int? _anchorBottomPx;

    /// <summary>When the last panel closed: a click on the tray icon that closed it by deactivation must not reopen it.</summary>
    internal static DateTime LastClosed { get; private set; }

    public QuickPanel(QuickActions actions, UpdateCoordinator updates) : this()
    {
        _vm = new MainViewModel(actions, updates);
        DataContext = _vm;
        BindCharge(_vm);
        _vm.ShowAutomationRequested += OpenWindow;
        _vm.InstallRequested += OpenWindow;
        // Battery and power source only: the panel never asks for the full counter sample.
        Loaded += (_, _) =>
        {
            _telemetry = _vm.Live.Acquire(detailed: false);
            App.RunGuarded(_vm.LoadAsync);
        };
        Closed += (_, _) =>
        {
            _telemetry?.Dispose();
            _vm.Dispose();
        };
    }

    /// <summary>For render checks, which supply their own DataContext.</summary>
    public QuickPanel()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => { if (e.NewValue is not MainViewModel) BindPreview(e.NewValue); };
        SourceInitialized += (_, _) => Dwm.SetRoundCorners(new WindowInteropHelper(this).Handle);
        Deactivated += (_, _) => { if (IsLoaded && !_closing) Close(); };
        // A write in progress finishes and verifies on its own; closing only stops the panel's sampling.
        Closing += (_, _) =>
        {
            _closing = true;
            LastClosed = DateTime.UtcNow;
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        // SizeChanged comes before WPF resizes the window (SizeToContent), so the window rect is still the old size here.
        // Place it from the new size now, then check against the real rect once WPF has resized it.
        SizeChanged += (_, e) =>
        {
            KeepAnchored((int)Math.Round(e.NewSize.Height * VisualTreeHelper.GetDpi(this).DpiScaleY));
            Dispatcher.BeginInvoke(() => KeepAnchored(null), System.Windows.Threading.DispatcherPriority.Loaded);
        };
    }

    bool _closing;
    int _areaTopPx;

    // Charging offers the modes that need no limits; Custom limits are set in the window.
    void BindCharge(MainViewModel vm)
    {
        var view = new CollectionViewSource { Source = vm.ChargeOptions }.View;
        view.Filter = o => o is OptionViewModel { Value: not PowerSettings.CustomChargeMode };
        ChargeList.ItemsSource = view;
        BindNotices(vm.Notices);
        vm.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(MainViewModel.ActiveCharge) or "") UpdateCustomNote(vm.ActiveCharge); };
    }

    void BindNotices(System.Collections.IEnumerable notices)
    {
        var view = new CollectionViewSource { Source = notices }.View;
        view.Filter = n => n is Notice { Severity: InfoSeverity.Error };
        NoticeList.ItemsSource = view;
    }

    void BindPreview(object? preview)
    {
        if (preview?.GetType().GetProperty("Notices")?.GetValue(preview) is System.Collections.IEnumerable notices) BindNotices(notices);
        if (preview?.GetType().GetProperty("ChargeOptions")?.GetValue(preview) is System.Collections.IEnumerable options)
        {
            var view = new CollectionViewSource { Source = options }.View;
            view.Filter = o => o is OptionViewModel { Value: not PowerSettings.CustomChargeMode };
            ChargeList.ItemsSource = view;
        }
        if (preview?.GetType().GetProperty("ActiveCharge")?.GetValue(preview) is string charge) UpdateCustomNote(charge);
    }

    void UpdateCustomNote(string activeCharge)
    {
        var custom = activeCharge.StartsWith("Custom", StringComparison.Ordinal);
        CustomNote.Text = custom ? $"In force: {activeCharge}. Change the limits in the window." : "";
        CustomNote.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Shows the panel next to the notification area, on the screen that holds the pointer. Placement is done in
    /// physical pixels after the window has moved to that screen, so mixed-DPI monitors can't skew it.
    /// </summary>
    public void OpenNearTray()
    {
        var cursor = System.Windows.Forms.Cursor.Position;
        var area = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
        Left = -32000;
        Top = -32000;
        Show();
        var hwnd = new WindowInteropHelper(this).Handle;
        // Move onto the target monitor first; WPF then rescales the panel for that monitor's DPI.
        Native.MoveTo(hwnd, area.Left, area.Top);
        UpdateLayout();
        var (width, height) = Native.Size(hwnd);
        var gap = (int)Math.Round(12 * VisualTreeHelper.GetDpi(this).DpiScaleX);
        var x = Math.Clamp(cursor.X - width / 2, area.Left + gap, Math.Max(area.Left + gap, area.Right - width - gap));
        int y;
        _areaTopPx = area.Top + gap;
        if (cursor.Y > (area.Top + area.Bottom) / 2)
        {
            _anchorBottomPx = area.Bottom - gap;
            y = Math.Max(_areaTopPx, _anchorBottomPx.Value - height);
        }
        else
        {
            y = area.Top + gap;
        }
        Native.MoveTo(hwnd, x, y);
        Activate();
    }

    // The panel grows as its data loads; keep its bottom edge on the taskbar, and its top on screen.
    void KeepAnchored(int? heightPx)
    {
        if (_anchorBottomPx is not { } bottom || _closing) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var (x, y, _, current) = Native.Rect(hwnd);
        var target = Math.Max(_areaTopPx, bottom - (heightPx ?? current));
        if (y != target) Native.MoveTo(hwnd, x, target);
    }

    static class Native
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        struct RECT { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

        const uint NoSize = 0x0001, NoZOrder = 0x0004, NoActivate = 0x0010;

        public static void MoveTo(IntPtr hwnd, int x, int y) => SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, NoSize | NoZOrder | NoActivate);

        public static (int X, int Y, int Width, int Height) Rect(IntPtr hwnd)
        {
            GetWindowRect(hwnd, out var r);
            return (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }

        public static (int Width, int Height) Size(IntPtr hwnd)
        {
            var r = Rect(hwnd);
            return (r.Width, r.Height);
        }
    }

    void OpenWindow()
    {
        if (Application.Current is App app) app.ShowMainWindow();
        Close();
    }

    void Charge_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OptionViewModel option } && !option.IsSelected) option.IsSelected = true;
    }

    void Thermal_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is FrameworkElement { DataContext: OptionViewModel option })
            App.RunGuarded(() => _vm.SetThermalModeAsync(option.Value));
    }

    void Fan_Click(object sender, RoutedEventArgs e)
    {
        if (_vm is not null && sender is FrameworkElement { DataContext: OptionViewModel option })
            App.RunGuarded(() => _vm.SetFanOptionAsync(option.Value));
    }

    void Open_Click(object sender, RoutedEventArgs e) => OpenWindow();

    void Quit_Click(object sender, RoutedEventArgs e)
    {
        Close();
        if (Application.Current is App app) app.ExitApp();
    }
}
