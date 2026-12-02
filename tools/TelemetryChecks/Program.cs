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
        if (args is ["--fan-bench", var secondsText, ..])
        {
            FanBench.Run(int.Parse(secondsText), args.Length > 2 ? args[2] : "Balanced", args.Length > 3 ? int.Parse(args[3]) : 2);
            return;
        }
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
        GpuChecks();
        Console.WriteLine("PASS: GPU engine and throttle decoding");
        AutomationChecks.Run();

        if (args.Contains("--live"))
        {
            Console.WriteLine(Task.Run(() =>
            {
                using var sampler = new TelemetrySampler();
                sampler.Read();
                Thread.Sleep(1000);
                return sampler.Read();
            }).Result);
            if (IntelGraphics.OpenError is { } error) Console.WriteLine($"Intel graphics library: {error}");
        }
        if (args.Contains("--render")) Render();
    }

    static void GpuChecks()
    {
        var engines = new Dictionary<string, double>
        {
            ["pid_1_luid_0x0_0x13e93_phys_0_eng_0_engtype_3D"] = 20,
            ["pid_2_luid_0x0_0x13e93_phys_0_eng_0_engtype_3D"] = 25,      // same engine, other process: summed
            ["pid_1_luid_0x0_0x13e93_phys_0_eng_3_engtype_VideoDecode"] = 30,
            ["pid_3_luid_0x0_0x2_phys_0_eng_0_engtype_Neural"] = 90,       // NPU: ignored
            ["pid_1_luid_0x0_0x13e93_phys_0_eng_9_engtype_"] = 70,         // untyped housekeeping: ignored
        };
        var (busy, engine) = TelemetrySampler.BusiestEngine(engines);
        Check(busy == 45 && engine == "3D", "busiest engine sums processes and skips NPU");
        Check(TelemetrySampler.BusiestEngine(new Dictionary<string, double>()).Percent is null, "no engines, no value");
        var idle = TelemetrySampler.BusiestEngine(new Dictionary<string, double> { ["pid_1_luid_0x0_0x1_phys_0_eng_0_engtype_3D"] = 0.2 });
        Check(idle.Percent == 0.2 && idle.Engine is null, "idle GPU names no engine");

        Check(IntelGraphics.DescribeThrottle(0) is null, "no throttle");
        Check(IntelGraphics.DescribeThrottle(IntelGraphics.ThrottleSoftwareRange | IntelGraphics.ThrottleHardwareRange) is null, "ranges aren't limits");
        Check(IntelGraphics.DescribeThrottle(IntelGraphics.ThrottleBurstPower | IntelGraphics.ThrottleThermal) == "Power limit, Thermal", "combined reasons");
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
        Directory.CreateDirectory("artifacts");
        foreach (var dark in new[] { false, true })
        {
            ThemeManager.Apply(app, dark);
            RenderTheme(app, dark ? "dark" : "light");
        }
        Console.WriteLine("PASS: Controls and Metrics fit at 600 and 560 DIPs wide in light and dark themes");
    }

    static TelemetryViewModel LiveFixture()
    {
        var sample = new TelemetrySample(
            DateTime.UtcNow,
            BatteryTelemetry.Decode(0x80000000, 2, -10106, 12923, 60403, 68607, 23, 70000)
                with { Serial = "00E1", Ppid = "CN0ABC12ABCDE1234567A00" },
            new PowerStatus(false, 88, TimeSpan.FromMinutes(272)),
            "Best power efficiency",
            new DisplayState(120, true, 60, 60),
            new PowerBreakdown(3.2, 1.8, 0.1, 1.1),
            new CpuActivity(3100, 2000, 4, 12, 23, 85),
            new GpuActivity(new GpuClocks(900, 900, 2500, 400, 0), 4, "3D"));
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
        return new TelemetryViewModel(sample, thermalFixture,
            fanMetrics: "4,480 / 4,510 RPM", thermalProfileMetrics: "Ultra", windowsPowerModeMetrics: "Best performance",
            powerLinkMetrics: "Following Windows", fanControlMetrics: "Following Balanced · EC CPU 62 °C → 4,500 RPM",
            fanLoopCost: "Polling every 2 s: median 38 ms, p95 51 ms per step");
    }

    static void RenderTheme(Application app, string theme)
    {
        OptionViewModel Option(string value, string label) =>
            new(new(value, label, ""), value == "PrimAcUse", _ => { })
            { IsSelected = value == "Custom" };
        OptionViewModel InstantOption(string value, string label, bool active) =>
            new(new(value, label, ""), active, _ => { }) { IsSelected = active };
        var liveVm = LiveFixture();
        var thermalChoices = new[] { new ThermalChoice("Unchanged", null), new ThermalChoice("Optimized", "Optimized"), new ThermalChoice("Quiet", "Quiet"), new ThermalChoice("Ultra", "UltraPerformance") };
        var fanChoices = new[] { new FanChoice("BIOS auto", FanSetting.Auto), new FanChoice("Quiet", FanSetting.ForCurve("Quiet")), new FanChoice("Balanced", FanSetting.ForCurve("Balanced")), new FanChoice("Turbo", FanSetting.ForCurve("Turbo")) };
        RulePreview Rule(string label, int thermal, int fan, bool current = false) => new()
        {
            Label = label, IsCurrent = current, ThermalChoices = new(thermalChoices), FanChoices = new(fanChoices),
            Thermal = thermalChoices[thermal], Fan = fanChoices[fan],
        };
        var preview = new SettingsPreview
        {
            Device = new DeviceInfo("XPS 14 DA14260", "fixture"), Live = liveVm,
            ActiveCharge = "Primarily AC use",
            ActiveThermalSummary = "Ultra · Best performance",
            ThermalDescription = "Maximum sustained power and cooling headroom. Follows Windows: Best performance.",
            ActiveFanSummary = "Balanced · 4,480 / 4,510 RPM",
            FanRpmReadout = "4,480 / 4,510 RPM",
            FanDescription = "Balanced curve in Best performance · EC CPU 62 °C → 4,500 RPM.",
            PendingCharge = "→ Custom 50–80%",
            HasPendingCharge = true, Status = "Preview · fixture data", StatusIsError = false,
            CanRefresh = true, IsLoaded = true, CanApply = true, ApplyLabel = "Write to BIOS", IsCustomCharge = true,
            StartMin = 50, StartMax = 95, StopMin = 55, StopMax = 100, ChargeStart = 50d, ChargeStop = 80d,
            SelectedChargeDescription = "You choose when charging starts and stops.",
            Updates = new UpdatesPreview { HasUpdate = true, UpdateTitle = "XPS Manager v3.1.0 is available", Status = "v3.1.0 is ready to install." },
            ChargeOptions = [Option("Adaptive", "Adaptive"), Option("Standard", "Standard"), Option("Express", "ExpressCharge"), Option("PrimAcUse", "Primarily AC use"), Option("Custom", "Custom")],
            ThermalOptions = [InstantOption("Optimized", "Optimized", false), InstantOption("Cool", "Cool", false), InstantOption("Quiet", "Quiet", false), InstantOption("UltraPerformance", "Ultra", true)],
            FanOptions = [InstantOption("auto", "BIOS auto", false), InstantOption("curve:Quiet", "Quiet", false), InstantOption("curve:Balanced", "Balanced", true), InstantOption("curve:Turbo", "Turbo", false), InstantOption("fixed", "Fixed", false)],
            Automation = new AutomationPreview
            {
                OptimizerInstalled = theme == "light",
                Rules = [Rule("Best power efficiency", 2, 1), Rule("Balanced", 1, 0), Rule("Best performance", 3, 2, current: true), Rule("Energy saver", 2, 0)],
                CurveNames = ["Quiet", "Balanced", "Turbo"], SelectedCurve = "Balanced", EditName = "Balanced",
                EditPoints = FanCurve.Presets[1].Points, LiveTemp = 62, LiveRpm = 3800,
                CurveMessage = "Preset restored. Save curve to keep it.",
                LoopText = "Following Balanced · EC CPU 62 °C → 3,800 RPM",
                LoopCost = "Polling every 2 s: median 38 ms, p95 51 ms per step, 0.12% of one CPU · 300 steps, 4 writes",
            },
        };
        var window = new MainWindow { DataContext = preview };
        // Render the actual content without showing the window or invoking its live Loaded handler.
        var content = (FrameworkElement)window.Content;
        const int previewHeight = 820; // Reserve 40 DIPs for native window chrome at the 860-DIP default height.

        void Layout(int width)
        {
            content.Width = width;
            content.Height = previewHeight;
            content.Measure(new Size(width, previewHeight));
            content.Arrange(new Rect(0, 0, width, previewHeight));
            app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            content.UpdateLayout();
        }

        void Save(string name, int width, double dpi = 96)
        {
            var scale = dpi / 96;
            var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(previewHeight * scale), dpi, dpi, PixelFormats.Pbgra32);
            bitmap.Render(content);
            using var file = File.Create($"artifacts/{name}-{theme}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            encoder.Save(file);
        }

        foreach (var (tab, scrollName, mustFit) in new[] { ("SettingsTab", "SettingsScroll", true), ("AutomationTab", "AutomationScroll", false), ("ActivityTab", "ActivityScroll", true), ("AppTab", "AppScroll", false) })
        {
            ((System.Windows.Controls.RadioButton)window.FindName(tab)).IsChecked = true;
            Layout(600);
            var scroll = (System.Windows.Controls.ScrollViewer)window.FindName(scrollName);
            Console.WriteLine($"{theme} {tab}: viewport={scroll.ViewportHeight:0.0}, content={scroll.ExtentHeight:0.0}");
            Save(tab.Replace("Tab", "").ToLowerInvariant(), 600);
            if (tab == "SettingsTab") Save("controls-150", 600, 144);
            if (mustFit) Check(scroll.ScrollableHeight < 1, $"{theme} {tab} fits at default size (overflow {scroll.ScrollableHeight:0.0})");
            Layout(560);
            if (mustFit) Check(scroll.ScrollableHeight < 1, $"{theme} {tab} fits at 560 DIPs wide (overflow {scroll.ScrollableHeight:0.0})");
        }
        Console.WriteLine($"Rendered artifacts/*-{theme}.png (fixture data)");
    }

    static void Check(bool passed, string name) { if (!passed) throw new Exception($"Failed: {name}"); }
}
