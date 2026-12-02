using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XpsManager.Core;
using XpsManager.App;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        try { Run(args); return 0; }
        catch (Exception e)
        {
            // Test failures must produce a nonzero CI/console result, never a Windows crash dialog.
            Console.Error.WriteLine(e);
            return 1;
        }
    }

    static void Run(string[] args)
    {
        var discharge = BatteryTelemetry.Decode(0x80000000, 2, -10106, 12923, 63873, 68607, 23);
        Check(discharge.State == "Discharging" && discharge.Watts == -10.106 && discharge.Volts == 12.923
            && discharge.RemainingWh == 63.873 && discharge.FullWh == 68.607 && discharge.Cycles == 23, "absolute units");
        Check(BatteryTelemetry.Decode(0, 5, 20000, 12000, 1, 2, 1).State == "Charging", "charging on AC");
        Check(BatteryTelemetry.Decode(0, 1, 0, 12000, 1, 2, 1).State == "Idle", "idle on AC");
        var unknown = BatteryTelemetry.Decode(0, 0, int.MinValue, uint.MaxValue, uint.MaxValue, uint.MaxValue, 0);
        Check(unknown.Watts is null && unknown.Volts is null && unknown.RemainingWh is null && unknown.FullWh is null && unknown.Cycles is null, "unknown values");
        var relative = BatteryTelemetry.Decode(0x40000000, 2, -50, 12000, 80, 100, 23);
        Check(relative.Watts is null && relative.RemainingWh is null && relative.FullWh is null && relative.Volts == 12, "relative units");
        Console.WriteLine("PASS: battery decoding checks");
        var health = BatteryTelemetry.Decode(0, 2, -10000, 12000, 63000, 68600, 23, 70000);
        Check(Math.Abs(health.HealthPercent!.Value - 98) < 0.001, "health uses full capacity, not remaining charge");
        Check(BatteryTelemetry.Decode(0, 1, 0, 12000, 1, 2, 1, 0).HealthPercent is null, "zero design capacity");
        Check(BatteryTelemetry.Decode(0x40000000, 1, 0, 12000, 1, 2, 1, 3).HealthPercent is null, "relative health unavailable");
        Check(unknown.HealthPercent is null, "unknown health unavailable");
        Console.WriteLine("PASS: battery health checks");

        EstimatorChecks();
        Console.WriteLine("PASS: battery estimator checks");
        PowerSettingsChecks.Run();
        FanControlChecks.Run();
        ThermalAndPowerChecks.Run();
        BatteryIdentityChecks();
        Console.WriteLine("PASS: battery firmware identity checks");

        if (args.Contains("--live")) Console.WriteLine(Task.Run(TelemetrySample.Read).Result);
        if (args.Contains("--render")) Render();
    }

    static void BatteryIdentityChecks()
    {
        const string ppid = "CN0ABC12ABCDE1234567A00"; // synthetic identifier, never real machine data
        byte[] Record(byte type, params string[] strings) => new byte[] { type, 4, 0, 0 }
            .Concat(System.Text.Encoding.ASCII.GetBytes(string.Join('\0', strings) + "\0\0")).ToArray();
        var battery = Record(22, "DELL ABC123", ppid);
        Check(BatteryIdentity.FindPpid(battery) == ppid, "Dell type 22 PPID");
        Check(BatteryIdentity.FindPpid(Record(1, "DELL ABC123", ppid)) is null, "ignore identifiers outside battery record");
        Check(BatteryIdentity.FindPpid(Record(22, "OTHER ABC123", ppid)) is null, "do not infer Dell identity on other batteries");
        Check(BatteryIdentity.FindPpid(battery.Concat(battery).ToArray()) is null, "multiple batteries are ambiguous");
        Check(BatteryIdentity.FindPpid(battery[..^1]) is null, "truncated string table");
        Check(BatteryIdentity.FindPpid([22, 0, 0, 0]) is null, "invalid structure length");
    }

    static void EstimatorChecks()
    {
        var t0 = new DateTime(2026, 10, 18, 12, 0, 0, DateTimeKind.Utc);
        var tenWatts = BatteryTelemetry.Decode(0x80000000, 2, -10000, 12000, 50000, 68000, 23);
        var estimator = new BatteryEstimator();
        estimator.Add(t0, tenWatts);
        Check(estimator.AverageW is null && estimator.TimeLeft(tenWatts) is null, "no estimate from one reading");
        for (int i = 1; i <= 59; i++) estimator.Add(t0.AddSeconds(i), tenWatts);
        Check(estimator.AverageW is null, "no estimate before a full minute");
        estimator.Add(t0.AddSeconds(60), tenWatts);
        Check(Math.Abs(estimator.AverageW!.Value - 10) < 1e-9, "steady draw averages to itself");
        Check(Math.Abs(estimator.TimeLeft(tenWatts)!.Value.TotalHours - 5) < 1e-6, "50 Wh at 10 W is 5 h");
        Check(Math.Abs(estimator.UsedWh - 10 * 60 / 3600.0) < 1e-9, "energy integrates watts over time");

        // A spike moves the average only part of the way: smoothing over about a minute.
        var spike = BatteryTelemetry.Decode(0x80000000, 2, -40000, 12000, 50000, 68000, 23);
        estimator.Add(t0.AddSeconds(61), spike);
        Check(estimator.AverageW is > 10 and < 11, "one-second spike barely moves the average");

        // A gap (sleep, minimised) restarts the average but keeps the session total.
        var used = estimator.UsedWh;
        estimator.Add(t0.AddSeconds(90), tenWatts);
        Check(estimator.AverageW is null && estimator.UsedWh == used, "gap restarts averaging");

        var charging = BatteryTelemetry.Decode(0x80000000, 4, 20000, 12000, 48000, 68000, 23);
        estimator.Add(t0.AddSeconds(91), charging);
        Check(estimator.AverageW is null, "charging clears the discharge average");
        Check(Math.Abs(BatteryEstimator.TimeToFull(charging)!.Value.TotalHours - 1) < 1e-6, "20 Wh to go at 20 W is 1 h");
        Check(BatteryEstimator.TimeToFull(tenWatts) is null, "no time-to-full while discharging");

        Check(TelemetryViewModel.Duration(TimeSpan.FromMinutes(250)) == "4 h 10 m", "hours and minutes");
        Check(TelemetryViewModel.Duration(TimeSpan.FromSeconds(20)) == "1 m", "under a minute rounds up to 1 m");
    }

    static void Render()
    {
        var app = new Application();
        foreach (var name in new[] { "Tokens", "Controls" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri($"pack://application:,,,/XpsManager;component/Themes/{name}.xaml") });
        var sample = new TelemetrySample(
            DateTime.UtcNow,
            BatteryTelemetry.Decode(0x80000000, 2, -10106, 12923, 60403, 68607, 23, 70000)
                with { Serial = "00E1", Ppid = "CN0ABC12ABCDE1234567A00" },
            new PowerStatus(false, 88, TimeSpan.FromMinutes(272)));
        var thermalFixture = new ThermalSnapshot(true, "Dell EC",
        [
            new("CPU (EC)", 62, 0x00, "Dell EC CPU temperature sensor."),
            new("Zone 1", 48, 0x33, "Dell EC board/skin thermal sensor."),
            new("Zone 2", 47, 0x33, "Dell EC board/skin thermal sensor."),
            new("Zone 3", 53, 0x33, "Dell EC board/skin thermal sensor.", IsWarm: true),
            new("Zone 4", 49, 0x33, "Dell EC board/skin thermal sensor."),
            new("Board / VR", 50, 0x52, "Dell EC regulator/board thermal sensor."),
            new("Ambient", 42, 0x44, "Dell EC internal chassis/ambient sensor."),
            new("Zone 5", 36, 0x33, "Dell EC board/skin thermal sensor."),
        ]);
        var liveVm = new TelemetryViewModel(
            sample,
            thermalFixture,
            fanMetrics: "5,480 / 5,510 RPM",
            thermalProfileMetrics: "Ultra",
            windowsPowerModeMetrics: "Best performance",
            powerLinkMetrics: "Linked");
        var panel = new ActivityPanel { Width = 544, DataContext = liveVm };
        var border = new System.Windows.Controls.Border { Background = (Brush)app.FindResource("Paper"), Padding = new Thickness(28), Child = panel };
        border.Measure(new Size(600, 1000));
        border.Arrange(new Rect(border.DesiredSize));
        app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        border.UpdateLayout();
        border.Measure(new Size(600, 1000));
        border.Arrange(new Rect(border.DesiredSize));
        border.UpdateLayout();
        var bitmap = new RenderTargetBitmap(600, (int)Math.Ceiling(border.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(border);
        Directory.CreateDirectory("artifacts");
        using var file = File.Create("artifacts/activity-panel.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(file);
        Console.WriteLine("Rendered artifacts/activity-panel.png (fixture data)");
        RenderSettings(app, liveVm);
    }

    static void RenderSettings(Application app, TelemetryViewModel liveVm)
    {
        OptionViewModel Option(string value, string label) =>
            new(new(value, label, ""), value == "PrimAcUse", _ => { })
            { IsSelected = value == "Custom" };
        OptionViewModel InstantOption(string value, string label, bool active) =>
            new(new(value, label, ""), active, _ => { }) { IsSelected = active };
        var window = new MainWindow { DataContext = new SettingsPreview
        {
            Device = new DeviceInfo("XPS 14 DA14260", "fixture"), Live = liveVm,
            ActiveCharge = "Primarily AC use",
            ActiveThermalSummary = "Ultra · Best performance",
            ThermalDescription = "Maximum sustained power and cooling headroom. Linked: Best performance.",
            ActiveFanSummary = "Custom 5,500 · 5,480 / 5,510 RPM",
            FanRpmReadout = "5,480 / 5,510 RPM",
            FanDescription = "Holds target RPM (3,000–6,800). Stays active if closed; resets on sleep.",
            PendingCharge = "→ Custom 50–80%",
            HasPendingCharge = true, Status = "Preview · fixture data", StatusIsError = false,
            CanRefresh = true, IsLoaded = true, CanApply = true, ApplyLabel = "Write to BIOS", IsCustomCharge = true,
            StartMin = 50, StartMax = 95, StopMin = 55, StopMax = 100, ChargeStart = 50d, ChargeStop = 80d,
            IsCustomFan = true, FanMinRpm = FanController.MinTargetRpm, FanMaxRpm = FanController.MaxTargetRpm,
            FanRpmStep = FanController.TargetRpmStep, TargetFanRpm = 5500d, TargetFanRpmLabel = "5,500",
            SelectedChargeDescription = "You choose when charging starts and stops.",
            ChargeOptions = new[] { Option("Adaptive", "Adaptive"), Option("Standard", "Standard"), Option("Express", "ExpressCharge"), Option("PrimAcUse", "Primarily AC use"), Option("Custom", "Custom") },
            ThermalOptions = new[] { InstantOption("Optimized", "Optimized", false), InstantOption("Cool", "Cool", false), InstantOption("Quiet", "Quiet", false), InstantOption("UltraPerformance", "Ultra", true) },
            FanOptions = new[] { InstantOption("Auto", "Auto", false), InstantOption("Custom", "Custom", true) }
        }};
        // Render the actual content without showing the window or invoking its live Loaded handler.
        var content = (FrameworkElement)window.Content;
        ((System.Windows.Controls.DockPanel)content).Background = (Brush)app.FindResource("Paper");
        const int previewHeight = 760; // Reserve 40 DIPs for native window chrome at the 800-DIP default height.
        content.Width = 600;
        content.Height = previewHeight;
        content.Measure(new Size(content.Width, content.Height));
        content.Arrange(new Rect(0, 0, content.Width, content.Height));
        app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        content.UpdateLayout();
        var settingsScroll = (System.Windows.Controls.ScrollViewer)window.FindName("SettingsScroll");
        Console.WriteLine($"Settings viewport={settingsScroll.ViewportHeight:0.0}, content={settingsScroll.ExtentHeight:0.0}");
        var bitmap = new RenderTargetBitmap(600, previewHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        using var output = File.Create("artifacts/charging.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(output);
        Console.WriteLine("Rendered artifacts/charging.png (fixture data)");
        Check(settingsScroll.ScrollableHeight < 1, $"Settings fits at default size (overflow {settingsScroll.ScrollableHeight:0.0})");
        // DPI changes raster size, not the WPF layout; verify a 150% export matching the user's screenshot.
        var scaled = new RenderTargetBitmap(900, (int)(previewHeight * 1.5), 144, 144, PixelFormats.Pbgra32);
        scaled.Render(content);
        using (var file = File.Create("artifacts/charging-150.png"))
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(scaled));
            png.Save(file);
        }
        ((System.Windows.Controls.RadioButton)window.FindName("ActivityTab")).IsChecked = true;
        ((ActivityPanel)window.FindName("Activity")).DataContext = liveVm;
        app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        content.UpdateLayout();
        var activityScroll = (System.Windows.Controls.ScrollViewer)window.FindName("ActivityScroll");
        Console.WriteLine($"Metrics viewport={activityScroll.ViewportHeight:0.0}, content={activityScroll.ExtentHeight:0.0}");
        Check(activityScroll.ScrollableHeight < 1, $"Metrics fits at default size (overflow {activityScroll.ScrollableHeight:0.0})");
        var activity = new RenderTargetBitmap(600, previewHeight, 96, 96, PixelFormats.Pbgra32);
        activity.Render(content);
        using (var file = File.Create("artifacts/battery-details.png"))
        {
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(activity));
            png.Save(file);
        }
        // A shorter window can scroll as an accessibility fallback; the supported narrow width still fits.
        content.Width = 560;
        foreach (var (tab, scrollName) in new[] { ("SettingsTab", "SettingsScroll"), ("ActivityTab", "ActivityScroll") })
        {
            ((System.Windows.Controls.RadioButton)window.FindName(tab)).IsChecked = true;
            content.Measure(new Size(560, previewHeight));
            content.Arrange(new Rect(0, 0, 560, previewHeight));
            app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            content.UpdateLayout();
            var scroll = (System.Windows.Controls.ScrollViewer)window.FindName(scrollName);
            Check(scroll.ScrollableHeight < 1, $"{tab} fits at 560 DIPs wide (overflow {scroll.ScrollableHeight:0.0})");
        }
        Console.WriteLine("PASS: both Controls and Metrics tabs fit at 600 and 560 DIPs wide");
    }

    static void Check(bool passed, string name) { if (!passed) throw new Exception($"Failed: {name}"); }
}
