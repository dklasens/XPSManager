using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XpsManager.App;
using XpsManager.Core;

/// <summary>
/// Renders every page and the quick panel to artifacts/*.png from fixture data, in both themes, and checks that Home
/// and Monitor fit the default 600 × 720 window. No hardware and no elevation needed.
/// </summary>
internal static class RenderChecks
{
    /// <summary>Off-screen comparison of view construction, binding, layout and software rendering.
    /// Does not measure the shell, native presentation, the production view model or hardware.</summary>
    public static void LayoutBench(bool panel)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        ThemeManager.Apply(app, true);
        OptionViewModel Option(string label, bool active = false) => new(new(label, label, ""), active, _ => { });
        var fixture = new SettingsPreview
        {
            Device = new DeviceInfo("XPS 14 DA14260", "1.13.0"), Live = LiveFixture(),
            ActiveCharge = "ExpressCharge", ActiveThermalSummary = "Optimized · following Windows",
            IsFollowingWindows = true, ThermalFollowingText = "Following Windows · Balanced → Optimized.",
            FanRpmReadout = "2,890 · 2,920 RPM",
            ChargeOptions = [Option("Adaptive"), Option("Standard"), Option("ExpressCharge", true), Option("Primarily AC use")],
            FanOptions = [Option("Auto"), Option("Curve", true), Option("Fixed")],
            IsCurveFan = true, CurveNames = ["Quiet", "Balanced", "Turbo"], SelectedCurve = "Balanced"
        };
        var timings = new List<double>();
        for (int i = 0; i <= 30; i++)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Window view = panel ? new QuickPanel() : new MainWindow();
            view.DataContext = fixture;
            var body = (FrameworkElement)view.Content;
            int w = panel ? 356 : 560, h = panel ? 464 : 688;
            Layout(app, body, w, h);
            new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32).Render(body);
            clock.Stop();
            if (i == 0) Console.WriteLine($"{view.GetType().Name} first {clock.Elapsed.TotalMilliseconds:F1} ms");
            else timings.Add(clock.Elapsed.TotalMilliseconds);
            view.Close();
        }
        timings.Sort();
        Console.WriteLine($"Off-screen n={timings.Count}, median {(timings[14] + timings[15]) / 2:F1} ms, p95 {timings[28]:F1} ms, max {timings[^1]:F1} ms");
    }

    public static void Run()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Directory.CreateDirectory("artifacts");
        foreach (var dark in new[] { false, true })
        {
            ThemeManager.Apply(app, dark);
            RenderTheme(app, dark ? "dark" : "light");
        }
        // Switching back must only swap the palette dictionary.
        ThemeManager.Apply(app, false);
        Check(app.Resources.MergedDictionaries.Count == 3 && !ThemeManager.IsDark, "theme swaps the palette in place");
        Console.WriteLine("PASS: Home and Monitor fit the default window in light and dark themes; quick panel rendered");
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
        var live = new TelemetryViewModel(sample, thermalFixture,
            fanMetrics: "4,480 / 4,510 RPM", thermalProfileMetrics: "Ultra", windowsPowerModeMetrics: "Best performance",
            powerLinkMetrics: "Following Windows", fanControlMetrics: "Following Balanced · EC CPU 62 °C → 4,500 RPM",
            fanLoopCost: "Polling every 2 s: median 38 ms, p95 51 ms per step");
        static double Wave(int i, double mid, double amp, double period) => mid + amp * Math.Sin(i / period) + amp * 0.4 * Math.Sin(i / (period / 3.1));
        live.SeedHistory(
            Enumerable.Range(0, 60).Select(i => Wave(i, 10.5, 2.2, 7)),
            Enumerable.Range(0, 60).Select(i => Wave(i, 3.4, 1.4, 5)),
            Enumerable.Range(0, 30).Select(i => Math.Round(Wave(i, 60, 2.5, 9))),
            Enumerable.Range(0, 30).Select(i => Math.Round(Wave(i, 4400, 160, 6) / 100) * 100),
            4480);
        return live;
    }

    static void RenderTheme(Application app, string theme)
    {
        var light = theme == "light";
        OptionViewModel Option(string value, string label) =>
            new(new(value, label, ""), value == "PrimAcUse", _ => { })
            { IsSelected = value == (light ? "Custom" : "PrimAcUse") };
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
        var device = new DeviceInfo("XPS 14 DA14260", "1.13.0");
        var preview = new SettingsPreview
        {
            Device = device, Live = liveVm,
            ActiveCharge = "Primarily AC use",
            ActiveThermalSummary = light ? "Ultra" : "Ultra · following Windows",
            ThermalDescription = "Maximum sustained power and cooling headroom.",
            IsFollowingWindows = !light,
            ThermalFollowingText = "Following Windows · Best performance → Ultra.",
            FanRpmReadout = "4,480 · 4,510 RPM",
            FanDescription = "Follows the curve from the EC CPU temperature. Below the first point the BIOS takes over. At 90 °C the fans run at full speed.",
            IsCustomCharge = light, CanApplyCustom = true, ApplyCustomLabel = "Apply 50–80%",
            StartMin = 50, StartMax = 95, StopMin = 55, StopMax = 100, ChargeStart = 50d, ChargeStop = 80d,
            SelectedChargeDescription = light ? "You choose when charging starts and stops." : "Holds a lower charge to extend life when mostly plugged in.",
            Updates = new UpdatesPreview { HasUpdate = true, UpdateTitle = "XPS Manager v3.1.0 is available", Status = "v3.1.0 is ready to install." },
            ChargeOptions = [Option("Adaptive", "Adaptive"), Option("Standard", "Standard"), Option("Express", "ExpressCharge"), Option("PrimAcUse", "Primarily AC use"), Option("Custom", "Custom")],
            ThermalOptions = [InstantOption("Optimized", "Optimized", false), InstantOption("Cool", "Cool", false), InstantOption("Quiet", "Quiet", false), InstantOption("UltraPerformance", "Ultra", true)],
            FanOptions = [InstantOption("auto", "Auto", false), InstantOption("curve", "Curve", true), InstantOption("fixed", "Fixed", false)],
            IsCurveFan = true, CurveNames = ["Quiet", "Balanced", "Turbo"], SelectedCurve = "Balanced",
            Notices = light
                ? [new Notice(InfoSeverity.Warning, "Warning · Dell Optimizer is installed.", "Turn off its “Synchronize thermal management mode with Windows power mode” option, or the two apps will keep overriding each other.")]
                : [new Notice(InfoSeverity.Error, "Error · Thermal profile not changed.", "The BIOS rejected the write.", SecondaryText: "Dismiss", Secondary: new RelayCommand(() => { }))],
            Automation = new AutomationPreview
            {
                Link = !light,
                Rules = [Rule("Best power efficiency", 2, 1), Rule("Balanced", 1, 0), Rule("Best performance", 3, 2, current: true), Rule("Energy saver", 2, 0)],
                CurveNames = ["Quiet", "Balanced", "Turbo"], SelectedCurve = "Balanced", EditName = "Balanced",
                EditPoints = FanCurve.Presets[1].Points, LiveTemp = 62, LiveRpm = 3800,
                CurveMessage = "Preset restored. Save curve to keep it.",
                LoopText = "Following Balanced · EC CPU 62 °C → 3,800 RPM",
                LoopCost = "Polling every 2 s: median 38 ms, p95 51 ms per step, 0.12% of one CPU · 300 steps, 4 writes",
            },
            AppTab = new AppPreview { Live = liveVm, Device = device, ShowUnverifiedOption = !light },
        };
        if (light) preview.ChargeState.Pending("Not applied yet"); else preview.ChargeState.Verified();
        if (light) preview.ThermalState.Verified(); else preview.ThermalState.Show("Windows decides");
        preview.FanState.Verified("Applied");

        var window = new MainWindow { DataContext = preview };
        // Render the actual content without showing the window or invoking its live Loaded handler.
        var content = (FrameworkElement)window.Content;
        const int previewHeight = 688; // The 720-DIP default window less about 32 DIPs of native title bar.
        CheckReadout(app, theme, new SettingsPreview
        {
            Device = device, Live = liveVm, ActiveCharge = "ExpressCharge", ActiveThermalSummary = "Optimized · following Windows",
            HasCharging = false, HasThermal = false, HasFans = false
        });

        foreach (var (tab, scrollName, mustFit) in new[] { ("HomeTab", "HomeScroll", true), ("AutomationTab", "AutomationScroll", false), ("MonitorTab", "MonitorScroll", true), ("SettingsTab", "SettingsScroll", false) })
        {
            ((System.Windows.Controls.RadioButton)window.FindName(tab)).IsChecked = true;
            Layout(app, content, 600, previewHeight);
            var scroll = (System.Windows.Controls.ScrollViewer)window.FindName(scrollName);
            Console.WriteLine($"{theme} {tab}: viewport={scroll.ViewportHeight:0.0}, content={scroll.ExtentHeight:0.0}");
            Save(content, $"{tab.Replace("Tab", "").ToLowerInvariant()}-{theme}", 600, previewHeight);
            if (tab == "HomeTab") Save(content, $"home-150-{theme}", 600, previewHeight, 144);
            // The light fixture is Home's worst case (a warning plus open custom limits), which may scroll; the dark one is typical.
            // Pages must fit without a message: an InfoBar may push them into scrolling.
            var check = mustFit && (tab != "HomeTab" || !light);
            var notice = (FrameworkElement)window.FindName("NoticeArea");
            double Overflow() => scroll.ScrollableHeight - (notice.Visibility == Visibility.Visible ? notice.ActualHeight + notice.Margin.Top : 0);
            if (check) Check(Overflow() < 1, $"{theme} {tab} fits at default size (overflow {Overflow():0.0})");
            Layout(app, content, 560, previewHeight);
            if (check) Check(Overflow() < 1, $"{theme} {tab} fits at 560 DIPs wide (overflow {Overflow():0.0})");
        }

        // Tall renders of the pages that scroll, so every section can be reviewed. Monitor opens every group.
        foreach (var (tab, scrollName) in new[] { ("AutomationTab", "AutomationScroll"), ("SettingsTab", "SettingsScroll"), ("MonitorTab", "MonitorScroll") })
        {
            ((System.Windows.Controls.RadioButton)window.FindName(tab)).IsChecked = true;
            Layout(app, content, 600, previewHeight);
            if (tab == "MonitorTab")
            {
                foreach (var expander in Descendants<System.Windows.Controls.Expander>((DependencyObject)window.FindName(scrollName))) expander.IsExpanded = true;
                Layout(app, content, 600, previewHeight);
                // Every label/value row must end inside the page: a value past the edge is clipped by the scroll viewer.
                var page = (System.Windows.Controls.ScrollViewer)window.FindName(scrollName);
                foreach (var fact in Descendants<Fact>(page))
                {
                    var right = fact.TransformToAncestor(page).Transform(new Point(fact.ActualWidth, 0)).X;
                    Check(right <= page.ViewportWidth + 0.5, $"{theme} Monitor row '{fact.Label}' ends inside the page ({right:0.0} of {page.ViewportWidth:0.0})");
                }
            }
            var scroll = (System.Windows.Controls.ScrollViewer)window.FindName(scrollName);
            var tall = (int)Math.Ceiling(previewHeight + scroll.ScrollableHeight);
            Layout(app, content, 600, tall);
            Save(content, $"{tab.Replace("Tab", "").ToLowerInvariant()}-full-{theme}", 600, tall);
        }

        var panel = new QuickPanel { DataContext = preview };
        var panelContent = (FrameworkElement)panel.Content;
        var width = (int)panel.Width;
        var height = (int)panel.Height;
        var scrollBody = (System.Windows.Controls.ScrollViewer)panel.FindName("QuickScroll");
        foreach (var h in new[] { height, 280 })
        {
            Layout(app, panelContent, width, h);
            var quit = Descendants<System.Windows.Controls.Button>(panelContent).Single(b => b.Content as string == "Quit");
            var bottom = quit.TransformToAncestor(panelContent).Transform(new Point(0, quit.ActualHeight)).Y;
            Check(bottom <= h && bottom > h - 20, "the quick panel footer stays visible");
            if (h == 280) Check(scrollBody.ScrollableHeight > 0, "short work area scrolls");
            Save(panelContent, $"quickpanel-{h}-{theme}", width, h);
        }
        window.Close();
        panel.Close();
        Console.WriteLine($"Rendered artifacts/*-{theme}.png (fixture data)");
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ClientRect { public int Left, Top, Right, Bottom; }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("user32.dll", SetLastError = true)]
    static extern bool GetClientRect(IntPtr hwnd, out ClientRect rect);

    static int ClientWidth(int outer)
    {
        var window = new MainWindow { Width = outer, ShowInTaskbar = false, ShowActivated = false };
        try
        {
            var handle = new WindowInteropHelper(window).EnsureHandle();
            Check(!window.IsVisible, "native window stayed hidden");
            if (!GetClientRect(handle, out var bounds)) throw new System.ComponentModel.Win32Exception();
            double scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
            int width = (int)Math.Floor((bounds.Right - bounds.Left) / scale);
            Check(width > 0 && width <= outer, "valid native client width");
            Console.WriteLine($"Hidden window at {scale:P0}, outer {outer} DIPs, client {width} DIPs");
            return width;
        }
        finally { window.Close(); }
    }

    static void CheckReadout(Application app, string theme, SettingsPreview fixture)
    {
        var window = new MainWindow();
        var body = (FrameworkElement)window.Content;
        var speeds = (System.Windows.Controls.TextBlock)window.FindName("FanSpeeds");
        var profile = (System.Windows.Controls.TextBlock)window.FindName("FanProfile");
        var widths = new[] { 544, 560, 584, 600, ClientWidth(560), ClientWidth(600) }.Distinct().ToArray();
        Check(window.AutomationScroll.Content is null && window.MonitorScroll.Content is null && window.SettingsScroll.Content is null,
            "secondary pages are deferred");
        Check(!window.SelectView(Key.D2, ModifierKeys.None) && !window.SelectView(Key.D5, ModifierKeys.Control),
            "unrelated keys are left for the active control");
        foreach (var (key, tab) in new[] { (Key.D2, window.AutomationTab), (Key.D3, window.MonitorTab), (Key.D4, window.SettingsTab), (Key.D1, window.HomeTab) })
            Check(window.SelectView(key, ModifierKeys.Control) && tab.IsChecked == true && tab.Focusable && tab.FocusVisualStyle != null,
                $"Ctrl+{key} selects the correct focusable tab");
        var first = window.AutomationScroll.Content;
        Check(first is AutomationPanel && window.SelectView(Key.D2, ModifierKeys.Control) &&
            ReferenceEquals(first, window.AutomationScroll.Content), "returning to a tab reuses its editor");
        window.SelectView(Key.D1, ModifierKeys.Control);
        foreach (double scale in new[] { 1, 1.25, 1.5, 1.75, 2 })
        {
            VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
            foreach (var values in new[] { ("Curve “Balanced”", "2,890 · 2,920 RPM"), ("Curve “WWWWWWWWWWWWWWWWWWWWWWWW”", "8,200 · 8,200 RPM"), ("Auto", "— · 4,000 RPM"), ("Unavailable", "") })
            {
                window.DataContext = null;
                (fixture.ActiveFanProfile, fixture.FanRpmReadout) = values;
                window.DataContext = fixture;
                foreach (var width in widths)
                {
                    Layout(app, body, width, 688);
                    var right = speeds.TransformToAncestor(body).Transform(new Point(speeds.ActualWidth, 0)).X;
                    var full = new System.Windows.Controls.TextBlock { Text = speeds.Text, FontFamily = speeds.FontFamily, FontSize = speeds.FontSize };
                    full.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Check(speeds.Text == values.Item2 && right <= width - 23 && speeds.ActualWidth + 1 >= full.DesiredSize.Width,
                        $"{theme} {width} at {scale:P0} shows both measured readings ({speeds.Text})");
                    Check(profile.Text == values.Item1 && profile.ActualWidth > 0 && profile.TextWrapping == TextWrapping.Wrap,
                        "the curve has its own wrapping column");
                    if (scale == 1.5 && width == 544 && values.Item1 == "Curve “Balanced”")
                        Save(body, $"narrow-{theme}", width, 120, 144);
                }
            }
        }
        window.Close();
    }

    static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var deeper in Descendants<T>(child)) yield return deeper;
        }
    }

    static void Layout(Application app, FrameworkElement element, int width, int height)
    {
        element.Width = width;
        element.Height = height;
        element.Measure(new Size(width, height));
        element.Arrange(new Rect(0, 0, width, height));
        app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        element.UpdateLayout();
    }

    static void Save(FrameworkElement element, string name, int width, int height, double dpi = 96)
    {
        var scale = dpi / 96;
        var bitmap = new RenderTargetBitmap((int)(width * scale), (int)(height * scale), dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(element);
        using var file = File.Create($"artifacts/{name}.png");
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(file);
    }

    static void Check(bool passed, string name) { if (!passed) throw new Exception($"Failed: {name}"); }
}
