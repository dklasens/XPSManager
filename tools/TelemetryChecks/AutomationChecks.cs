using XpsManager.Core;

/// <summary>Fan curves, the fan safety state machine, the policy engine and the updater, all with fakes: no firmware access.</summary>
internal static class AutomationChecks
{
    public static void Run()
    {
        CurveChecks();
        Console.WriteLine("PASS: fan curve validation and interpolation");
        EngineChecks();
        Console.WriteLine("PASS: fan safety state machine (hysteresis, ramp, critical, sensor loss)");
        LoopChecks();
        Console.WriteLine("PASS: fan loop host (no polling on BIOS auto, restore on dispose, write failures)");
        PolicyChecks();
        Console.WriteLine("PASS: policy configuration, normalisation and JSON");
        EngineHostChecks();
        Console.WriteLine("PASS: policy engine follows Windows power mode");
        UpdaterChecks();
        Console.WriteLine("PASS: updater release selection and checksum parsing");
    }

    static void CurveChecks()
    {
        foreach (var preset in FanCurve.Presets) Check(preset.Validate() is null, $"preset {preset.Name} is valid");
        var curve = new FanCurve("Test", [new(50, 3000), new(70, 5000), new(85, 8200)]);
        Check(curve.Validate() is null, "valid curve");
        Check(curve.Evaluate(49.9) is null, "below the first point the BIOS controls the fans");
        Check(curve.Evaluate(50) == 3000, "first point");
        Check(curve.Evaluate(60) == 4000, "linear interpolation");
        Check(curve.Evaluate(61) == 4100, "interpolation snaps to 100 RPM");
        Check(curve.Evaluate(88) == 8200, "held at the last point above it");

        Check(new FanCurve("x", [new(50, 3000)]).Validate() is not null, "one point rejected");
        Check(new FanCurve("x", [new(50, 3000), new(50, 4000)]).Validate() is not null, "equal temperatures rejected");
        Check(new FanCurve("x", [new(50, 5000), new(60, 4000)]).Validate() is not null, "falling speed rejected");
        Check(new FanCurve("x", [new(50, 2000), new(60, 4000)]).Validate() is not null, "speed below the firmware minimum rejected");
        Check(new FanCurve("x", [new(50, 3000), new(60, 9000)]).Validate() is not null, "speed above the firmware maximum rejected");
        Check(new FanCurve("x", [new(50, 3000), new(FanCurveEngine.CriticalC, 8200)]).Validate() is not null, "points at the critical temperature rejected");
        Check(new FanCurve("x", [new(50, 3050), new(60, 4000)]).Validate() is not null, "speeds off the 100 RPM step rejected");
        Check(new FanCurve("", [new(50, 3000), new(60, 4000)]).Validate() is not null, "empty name rejected");
        Check(new FanCurve("a\nb", [new(50, 3000), new(60, 4000)]).Validate() is not null, "control characters rejected");
    }

    static void EngineChecks()
    {
        var curve = new FanCurve("Test", [new(50, 3000), new(70, 5000), new(85, 8200)]);

        // BIOS auto: one restore to make sure the firmware is in control, then nothing.
        var engine = new FanCurveEngine();
        Check(engine.Step(60).Command.Kind == FanCommandKind.RestoreBios, "auto setting restores BIOS control once");
        Check(engine.Step(60).Command.Kind == FanCommandKind.None, "auto setting is then silent");

        engine.Configure(FanSetting.ForCurve("Test"), curve);
        var d = engine.Step(45);
        Check(d.Command.Kind == FanCommandKind.None && d.State == FanControlState.Bios, "below the curve leaves the BIOS in control");
        d = engine.Step(60);
        Check(d.Command is { Kind: FanCommandKind.SetRpm, Rpm: 4000, EnterManual: true } && d.State == FanControlState.Curve, "crossing the first point enters manual at the curve speed");
        d = engine.Step(60.4);
        Check(d.Command.Kind == FanCommandKind.None, "changes under 100 RPM are not written");
        d = engine.Step(70);
        Check(d.Command is { Kind: FanCommandKind.SetRpm, Rpm: 5000, EnterManual: false }, "rising temperature raises speed immediately");
        d = engine.Step(68);
        Check(d.Command.Kind == FanCommandKind.None, "a small dip holds speed (hysteresis)");
        d = engine.Step(55);
        Check(d.Command is { Kind: FanCommandKind.SetRpm, Rpm: 4700 }, "falling speed is ramp-limited");
        engine.Step(55); engine.Step(55); engine.Step(55);
        d = engine.Step(55);
        Check(d.TargetRpm == 3800, "ramp settles at the hysteresis target");
        d = engine.Step(48);
        Check(engine.IsManual && d.State == FanControlState.Curve && d.Command.Kind != FanCommandKind.RestoreBios, "within hysteresis below the start stays manual");
        d = engine.Step(46.9);
        Check(d.Command.Kind == FanCommandKind.RestoreBios && d.State == FanControlState.Bios && !engine.IsManual, "below start minus hysteresis returns to the BIOS");

        // Critical latch: full speed, never a handback to the (possibly slower) BIOS.
        engine.Step(80);
        d = engine.Step(FanCurveEngine.CriticalC);
        Check(d.Command is { Kind: FanCommandKind.SetRpm, Rpm: FanController.MaxTargetRpm } && d.State == FanControlState.Critical && engine.IsManual,
            "critical temperature runs the fans at full speed");
        d = engine.Step(86);
        Check(d.Command.Kind == FanCommandKind.None && d.State == FanControlState.Critical && d.TargetRpm == FanController.MaxTargetRpm,
            "full speed holds until the release temperature");
        d = engine.Step(null);
        Check(d.Command.Kind == FanCommandKind.None && d.State == FanControlState.Critical, "a single missing reading keeps full speed");
        d = engine.Step(FanCurveEngine.CriticalReleaseC);
        Check(d.State == FanControlState.Curve && engine.IsManual, "below the release temperature the curve takes over again");
        d = engine.Step(70);
        Check(d.Command is { Kind: FanCommandKind.SetRpm, Rpm: FanController.MaxTargetRpm - FanCurveEngine.RampDownPerStep },
            "from full speed the curve eases down, at most one ramp step at a time");

        // From BIOS control (below the curve's start) straight to a hot reading: manual mode at full speed.
        var cold = new FanCurveEngine();
        cold.Configure(FanSetting.ForCurve("Test"), curve);
        cold.Step(40);
        Check(cold.Step(95).Command is { Kind: FanCommandKind.SetRpm, Rpm: FanController.MaxTargetRpm, EnterManual: true }, "a hot reading from BIOS control enters manual at full speed");

        // A low fixed speed cannot hold the fans down while it is hot.
        var low = new FanCurveEngine();
        low.Configure(FanSetting.ForRpm(3000), null);
        low.Step(60);
        Check(low.Step(92).Command is { Kind: FanCommandKind.SetRpm, Rpm: FanController.MaxTargetRpm }, "critical overrides a low fixed speed");
        Check(low.Step(84).Command is { Kind: FanCommandKind.SetRpm, Rpm: 3000 } , "the fixed speed returns below the release temperature");

        // Sensor loss.
        var lossy = new FanCurveEngine();
        lossy.Configure(FanSetting.ForRpm(5000), null);
        Check(lossy.Step(60).Command is { Kind: FanCommandKind.SetRpm, Rpm: 5000, EnterManual: true }, "fixed speed enters manual");
        Check(lossy.Step(null).Command.Kind == FanCommandKind.None, "one missing reading holds");
        Check(lossy.Step(double.NaN).Command.Kind == FanCommandKind.None, "two missing readings hold");
        d = lossy.Step(null);
        Check(d.Command.Kind == FanCommandKind.RestoreBios && d.State == FanControlState.SafetyBios, "three missing readings hand control to the BIOS");
        Check(lossy.Step(130).Command.Kind == FanCommandKind.None, "an implausible reading counts as missing, BIOS stays in control");
        Check(lossy.Step(60).Command is { Kind: FanCommandKind.SetRpm, EnterManual: true }, "fixed speed resumes with a valid reading");

        // Invalidate after resume re-enters manual.
        lossy.Invalidate();
        Check(lossy.Step(60).Command is { Kind: FanCommandKind.SetRpm, EnterManual: true }, "resume re-asserts manual mode");

        // A curve setting without a valid curve falls back to BIOS auto.
        var bad = new FanCurveEngine();
        bad.Configure(FanSetting.ForCurve("Missing"), null);
        Check(bad.Setting.Kind == FanSettingKind.Auto, "missing curve falls back to BIOS auto");

        // Switching back to auto from manual restores the BIOS.
        lossy.Configure(FanSetting.Auto, null);
        Check(lossy.Step(60).Command.Kind == FanCommandKind.RestoreBios, "switching to auto restores the BIOS");
    }

    static void LoopChecks()
    {
        var hw = new FakeLoopHardware { Temp = 60 };
        var loop = new FanCurveLoop(hw, (_, _) => { });
        loop.Apply(FanSetting.Auto, null, 2);
        Check(hw.Ops.SequenceEqual(["RestoreAuto"]) && hw.Reads == 0, "BIOS auto reads no sensors and restores once");
        hw.Ops.Clear();
        loop.Apply(FanSetting.ForRpm(5200), null, 2);
        Check(hw.Ops.SequenceEqual(["Apply:5200:manual"]) && hw.Reads == 1, "fixed speed enters manual mode");
        Check(loop.State.State == FanControlState.Fixed && loop.State.CpuTempC == 60, "state reports the reading");
        hw.Ops.Clear();
        hw.Fail = true;
        loop.Apply(FanSetting.ForRpm(6000), null, 2);
        Check(loop.State.State == FanControlState.SafetyBios && loop.State.LastError is not null, "a failed write is reported as BIOS control");
        hw.Fail = false;
        hw.Ops.Clear();
        loop.Reassert();
        Check(hw.Ops.SequenceEqual(["Apply:6000:manual"]), "after a failed write, the next step re-enters manual mode");
        hw.Ops.Clear();
        loop.Dispose();
        Check(hw.Ops.SequenceEqual(["RestoreAuto"]), "disposing the loop returns fans to the BIOS");
    }

    static void PolicyChecks()
    {
        var config = new PolicyConfiguration
        {
            LinkWindowsPowerMode = true,
            Curves = [.. FanCurve.Presets, new FanCurve("Broken", [new(50, 9000)])],
            ManualFan = FanSetting.ForCurve("Nope"),
            IntervalSeconds = 99,
            Rules = new Dictionary<WindowsPowerMode, ModeRule>
            {
                [WindowsPowerMode.BestPerformance] = new("UltraPerformance", FanSetting.ForCurve("Turbo")),
                [WindowsPowerMode.Balanced] = new(" ", new FanSetting(FanSettingKind.Fixed, null, 1000)),
            },
        }.Normalize();
        Check(config.Curves.Count == 3 && config.FindCurve("Broken") is null, "invalid curves are dropped");
        Check(config.ManualFan == FanSetting.Auto, "unknown manual curve falls back to BIOS auto");
        Check(config.IntervalSeconds == PolicyConfiguration.MaxIntervalSeconds, "interval is clamped");
        Check(config.Rules.Count == 4, "missing rules are filled in");
        Check(config.Rules[WindowsPowerMode.Balanced] is { Thermal: null, Fan.Kind: FanSettingKind.Auto }, "blank thermal and invalid RPM are repaired");
        Check(config.FanFor(WindowsPowerMode.BestPerformance) == FanSetting.ForCurve("Turbo"), "linked fan follows the mode rule");
        Check((config with { LinkWindowsPowerMode = false }).FanFor(WindowsPowerMode.BestPerformance) == FanSetting.Auto, "unlinked fan uses the manual setting");

        var json = config.ToJson();
        var round = PolicyConfiguration.FromJson(json);
        Check(round.ToJson() == json, "configuration round-trips through JSON");
        Check(json.Contains("\"BestPerformance\"") && json.Contains("\"Curve\""), "enums are stored as names");

        Check(PolicyConfiguration.ResolveThermal("UltraPerformance", ["Optimized", "Performance"]) == "Performance", "Ultra resolves to Performance on older firmware");
        Check(PolicyConfiguration.ResolveThermal("Performance", ["UltraPerformance"]) == "UltraPerformance", "Performance resolves to UltraPerformance");
        Check(PolicyConfiguration.ResolveThermal("Cool", ["Optimized"]) is null, "missing profile is unresolved");

        Check(config.ModeForThermal("UltraPerformance", WindowsPowerMode.Balanced, true) == WindowsPowerMode.BestPerformance, "Ultra maps to Best performance");
        Check(config.ModeForThermal("Quiet", WindowsPowerMode.BestPerformance, false) == WindowsPowerMode.BestPowerEfficiency, "Quiet maps to Best power efficiency");
        Check(config.ModeForThermal("Cool", WindowsPowerMode.Balanced, true) is null, "an unmapped profile has no mode");

        var (edited, scope) = PolicyEdits.WithFan(config, FanSetting.ForCurve("Quiet"), WindowsPowerMode.BestPerformance);
        Check(scope == WindowsPowerMode.BestPerformance && edited.Rules[WindowsPowerMode.BestPerformance].Fan == FanSetting.ForCurve("Quiet"), "linked fan choice edits the current mode's rule");
        var (manual, none) = PolicyEdits.WithFan(config with { LinkWindowsPowerMode = false }, FanSetting.ForRpm(4321), WindowsPowerMode.BestPerformance);
        Check(none is null && manual.ManualFan == FanSetting.ForRpm(4300), "unlinked fan choice is the manual setting, snapped");
    }

    static void EngineHostChecks()
    {
        Check(PolicyConfiguration.Default.FanControlOnBattery, "curves run on battery by default");
        Check(PolicyConfiguration.FromJson("{}").FanControlOnBattery, "a stored configuration without the setting runs curves on battery");
        var store = new MemoryPolicyStore(new PolicyConfiguration
        {
            LinkWindowsPowerMode = true,
            FanControlOnBattery = false,
            Rules = new Dictionary<WindowsPowerMode, ModeRule>
            {
                [WindowsPowerMode.BestPerformance] = new("UltraPerformance", FanSetting.ForCurve("Turbo")),
                [WindowsPowerMode.BestPowerEfficiency] = new("Quiet", FanSetting.ForCurve("Quiet")),
                [WindowsPowerMode.Balanced] = new("Optimized", FanSetting.Auto),
            },
        });
        var windows = new FakeWindows { Mode = WindowsPowerMode.BestPerformance };
        var thermal = new FakeThermal { Current = "Optimized" };
        var hw = new FakeLoopHardware { Temp = 70 };
        bool? ac = true;
        using var engine = new PolicyEngine("test", store, windows, thermal, hw, () => ac);

        engine.ApplyNow();
        Check(thermal.Writes.SequenceEqual(["Performance"]), "Best performance applies Ultra (resolved to this BIOS's spelling)");
        Check(engine.FanState?.Setting == FanSetting.ForCurve("Turbo") && hw.Ops.Last().StartsWith("Apply:"), "Best performance runs the Turbo curve");

        engine.ApplyNow();
        Check(thermal.Writes.Count == 1, "an unchanged input causes no further firmware writes");

        // Unplugging with battery fan control turned off: curves give way to the BIOS.
        windows.Mode = WindowsPowerMode.BestPowerEfficiency;
        ac = false;
        hw.Ops.Clear();
        engine.ApplyNow();
        Check(thermal.Current == "Quiet", "Best power efficiency applies Quiet");
        Check(hw.Ops.SequenceEqual(["RestoreAuto"]) && engine.FanState?.Setting == FanSetting.Auto, "with battery fan control off, the BIOS controls the fans on battery");

        store.Write(store.Read() with { FanControlOnBattery = true });
        hw.Ops.Clear();
        engine.ApplyNow();
        Check(engine.FanState?.Setting == FanSetting.ForCurve("Quiet") && hw.Ops.Count == 1, "with battery curves allowed, the Quiet curve runs");

        // Link off: the thermal profile is left alone and the manual fan applies.
        store.Write(store.Read() with { LinkWindowsPowerMode = false, ManualFan = FanSetting.ForRpm(4000) });
        windows.Mode = WindowsPowerMode.BestPerformance;
        engine.ApplyNow();
        Check(thermal.Current == "Quiet" && engine.FanState?.Setting == FanSetting.ForRpm(4000), "unlinked: thermal untouched, manual fan applies");

        // A missing profile is reported, not invented.
        store.Write(store.Read() with { LinkWindowsPowerMode = true, Rules = new Dictionary<WindowsPowerMode, ModeRule> { [WindowsPowerMode.BestPerformance] = new("Cool", FanSetting.Auto) } });
        thermal.Available = ["Optimized", "Quiet", "Performance"];
        var before = thermal.Writes.Count;
        engine.ApplyNow();
        Check(thermal.Writes.Count == before, "an unsupported mapped profile is not written");

        // Without fan hardware (unverified model) the engine never touches fans.
        var noFans = new PolicyEngine("test", store, windows, thermal, null, () => true);
        noFans.ApplyNow();
        Check(!noFans.FanControlAvailable && noFans.FanState is null, "no fan hardware, no fan control");
        noFans.Dispose();
    }

    static void UpdaterChecks()
    {
        Check(Updater.ParseVersion("v3.1.0") == new Version(3, 1, 0), "tag with v prefix");
        Check(Updater.ParseVersion("3.1") == new Version(3, 1, 0), "two-part tag");
        Check(Updater.ParseVersion("3.1.0+abc") == new Version(3, 1, 0), "build metadata ignored");
        Check(Updater.ParseVersion("latest") is null, "non-version tag");

        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var sums = $"{hash}  XpsManager-3.1.0-win-x64.msi\n{hash.ToUpperInvariant().Replace('0', 'F')}  XpsManager.exe\n";
        Check(Updater.ExpectedHash(sums, "XpsManager-3.1.0-win-x64.msi") == hash, "GNU checksum line");
        Check(Updater.ExpectedHash(sums, "XpsManager.exe") is { Length: 64 }, "second checksum line");
        Check(Updater.ExpectedHash(sums, "other.zip") is null, "missing entry");
        Check(Updater.ExpectedHash("abc  XpsManager.exe", "XpsManager.exe") is null, "short hash rejected");

        GitHubRelease Release(string tag, params string[] assets) => new()
        {
            TagName = tag,
            HtmlUrl = $"https://github.com/{Updater.Repository}/releases/tag/{tag}",
            Assets = assets.Select(a => new GitHubAsset { Name = a, Url = $"https://github.com/{Updater.Repository}/releases/download/{tag}/{a}", Size = 1000 }).ToList(),
        };
        var current = new Version(3, 0, 0);
        var release = Release("v3.1.0", "XpsManager-3.1.0-win-x64.msi", "XpsManager.exe", "SHA256SUMS.txt", ReleaseSigning.SignatureAsset);
        Check(Updater.Evaluate(release, InstallKind.Msi, current)?.Payload.Name == "XpsManager-3.1.0-win-x64.msi", "MSI installs pick the MSI");
        Check(Updater.Evaluate(release, InstallKind.Portable, current)?.Payload.Name == "XpsManager.exe", "portable copies pick the EXE");
        Check(Updater.Evaluate(release, InstallKind.Msi, new Version(3, 1, 0)) is null, "same version is not an update");
        Check(Updater.Evaluate(Release("v3.1.0", "XpsManager.exe"), InstallKind.Portable, current) is null, "no checksum file, no update");
        Check(Updater.Evaluate(new GitHubRelease { TagName = "v9.0.0", Prerelease = true, Assets = release.Assets }, InstallKind.Msi, current) is null, "prereleases ignored");
        var foreign = Release("v3.1.0", "XpsManager.exe", "SHA256SUMS.txt", ReleaseSigning.SignatureAsset);
        foreign.Assets![0].Url = "https://example.com/XpsManager.exe";
        Check(Updater.Evaluate(foreign, InstallKind.Portable, current) is null, "downloads must come from GitHub");
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
    }

    sealed class FakeLoopHardware : IFanLoopHardware
    {
        public int? Temp { get; set; }
        public bool Fail { get; set; }
        public int Reads { get; private set; }
        public List<string> Ops { get; } = [];
        public int? ReadCpuCelsius() { Reads++; return Temp; }
        public void ApplyRpm(int rpm, bool enterManual)
        {
            Ops.Add($"Apply:{rpm}:{(enterManual ? "manual" : "update")}");
            if (Fail) throw new BiosException("simulated SMM failure");
        }
        public void RestoreAuto() => Ops.Add("RestoreAuto");
    }

    sealed class FakeWindows : IWindowsPowerModeClient
    {
        public WindowsPowerMode? Mode { get; set; }
        public WindowsPowerMode? Read() => Mode;
        public WindowsPowerState ReadState() => new(Mode, WindowsPowerMode.BestPerformance, WindowsPowerMode.BestPowerEfficiency, true);
        public void Set(WindowsPowerMode mode) => Mode = mode;
    }

    sealed class FakeThermal : IThermalProfiles
    {
        public string? Current { get; set; }
        public IReadOnlyList<string> Available { get; set; } = ["Optimized", "Cool", "Quiet", "Performance"];
        public List<string> Writes { get; } = [];
        public (string? Current, IReadOnlyList<string> Available) Read() => (Current, Available);
        public void Set(string value) { Writes.Add(value); Current = value; }
    }
}
