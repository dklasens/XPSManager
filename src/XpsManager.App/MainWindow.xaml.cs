using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using XpsManager.Core;

namespace XpsManager.App;

public partial class MainWindow : Window
{
    readonly MainViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _vm;
        Activity.DataContext = _vm.Live;
        MaxHeight = SystemParameters.WorkArea.Height;
        MaxWidth = SystemParameters.WorkArea.Width;
        MinWidth = Math.Min(MinWidth, MaxWidth);
        MinHeight = Math.Min(MinHeight, MaxHeight);
        Width = Math.Min(Width, MaxWidth);
        Height = Math.Min(Height, MaxHeight);
        SourceInitialized += (_, _) => PaintTitleBar();
        Loaded += (_, _) => RunGuarded(() => Task.WhenAll(_vm.LoadAsync(), _vm.Live.StartAsync()));
        Activated += (_, _) => RunGuarded(async () =>
        {
            if (!_vm.IsLoaded || _vm.IsBusy) return;
            await _vm.RefreshOnActivationAsync();
        });
        Closing += (_, e) => { if (_vm.IsWriting) e.Cancel = true; };
        Closed += (_, _) => _vm.Dispose();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _vm.Live.Pause();
                _vm.PauseFanPolling();
            }
            else
            {
                _vm.Live.Resume();
                _vm.ResumeFanPolling();
            }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F5 && _vm.CanRefresh)
            {
                e.Handled = true;
                RunGuarded(_vm.LoadAsync);
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.D1 or Key.D2)
            {
                e.Handled = true;
                (e.Key == Key.D1 ? SettingsTab : ActivityTab).IsChecked = true;
            }
        };
    }

    static void RunGuarded(Func<Task> action) => App.RunGuarded(action);

    void Refresh_Click(object sender, RoutedEventArgs e) => RunGuarded(_vm.LoadAsync);

    void Apply_Click(object sender, RoutedEventArgs e) => RunGuarded(_vm.ApplyAsync);

    void Revert_Click(object sender, RoutedEventArgs e) => _vm.Revert();

    void ThermalOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OptionViewModel option })
            RunGuarded(() => _vm.SetThermalModeAsync(option.Value));
    }

    void FanOption_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: OptionViewModel option } &&
            Enum.TryParse<FanMode>(option.Value, ignoreCase: true, out var mode))
            RunGuarded(() => _vm.SetFanModeAsync(mode));
    }

    // Run the real Windows title bar in graphite so it reads as the top of the readout band.
    // Windows 11 only; older builds ignore these attributes.
    void PaintTitleBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        SetDwmColor(hwnd, DwmwaCaptionColor, (Color)FindResource("GraphiteColor"));
        SetDwmColor(hwnd, DwmwaBorderColor, (Color)FindResource("GraphiteColor"));
        SetDwmColor(hwnd, DwmwaTextColor, (Color)FindResource("GraphiteInkColor"));
    }

    const int DwmwaBorderColor = 34;
    const int DwmwaCaptionColor = 35;
    const int DwmwaTextColor = 36;

    static void SetDwmColor(IntPtr hwnd, int attribute, Color color)
    {
        var colorRef = color.R | (color.G << 8) | (color.B << 16); // COLORREF is 0x00BBGGRR
        DwmSetWindowAttribute(hwnd, attribute, ref colorRef, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
