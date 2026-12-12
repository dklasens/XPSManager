using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using XpsManager.App;
using XpsManager.Core;

/// <summary>
/// Regression checks for the 2 December 2026 adversarial code review (findings 1–10 and extras), all with fake
/// firmware. Checks that need machine-wide objects (Global\ mutexes, an Administrators-owned folder) run when elevated
/// and are reported as skipped otherwise.
/// </summary>
internal static class ReviewChecks
{
    static readonly bool Elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static void Run()
    {
        TransitionChecks();
        HandbackChecks();
        Console.WriteLine("PASS: review 1 · a failed return to BIOS control is retried until the firmware accepts it");
        ThermalErrorChecks();
        Console.WriteLine("PASS: review 4 · a thermal-profile error does not stop the fan rule");
        StalledSensorChecks();
        Console.WriteLine("PASS: review 5 · a stalled sensor read is bounded, single, and advances the missing-reading rule");
        if (Elevated)
        {
            OwnershipChecks();
            Console.WriteLine("PASS: review 3 · one fan owner at a time, handed over on request");
            HandOverChecks();
            Console.WriteLine("PASS: review 3 · app-to-service hand-over on one shared fake controller: the app hands back before the service writes");
        }
        else Console.WriteLine("SKIP: review 3 · fan ownership needs Global\\ objects (run elevated)");
        SigningChecks();
        Console.WriteLine("PASS: review 6 · releases need the offline signature; Authenticode is verified, not just read");
        DownloadChecks();
        Console.WriteLine("PASS: review 6 · MSI and portable downloads: only the trusted fixture verifies (unsigned, wrong key, tampered, no key refused); unsigned update refused by a signed build");
        FolderChecks();
        Console.WriteLine(Elevated
            ? "PASS: review 8 · staging folders that others can write are rejected; protected ones accepted"
            : "PASS: review 8 · staging folders that others can write are rejected (protected case needs elevation)");
        ExtraChecks();
        Console.WriteLine("PASS: review extras · null curve points, field-level edits, metadata limits, shared telemetry");
        ServiceQueryChecks();
        Console.WriteLine("PASS: review extras · service existence: absent, running and stopped services");
        IdleStatusChecks();
        Console.WriteLine("PASS: review extras · steady BIOS auto reads no sensors and writes status once");
    }

    public static void TransitionChecks()
    {
        using (var trace = new TraceCheck())
        {
            trace.EnableEvents(PerformanceEvents.Log, System.Diagnostics.Tracing.EventLevel.Informational);
            PerformanceEvents.Log.UiPhase(1, "panel", "start", 0);
            PerformanceEvents.Log.BiosWait(1);
            PerformanceEvents.Log.ProviderCall("test");
            PerformanceEvents.Log.HardwareRefresh(2);
            Check(trace.Events.SequenceEqual([1, 2, 3, 4]), "timing markers can be captured without hardware");
        }
        SharedReadChecks();
        IsolatedHandoverChecks();
        var now = DateTime.UtcNow;
        var history = new TelemetryViewModel.History();
        for (int i = 0; i <= 60; i += 2) history.Add(now.AddSeconds(i), i);
        Check(history.Values.Count == 30 && history.Values[0].SecondsAgo == 58 && history.Values[^1].SecondsAgo == 0,
            "two-second samples cover one minute");
        history.Add(now.AddSeconds(61), null);
        history.Add(now.AddSeconds(62), 10);
        Check(history.Values[^1].BreakBefore, "a missing reading breaks the plot");
        history.Add(now.AddSeconds(72), 20);
        Check(history.Values[^1].BreakBefore, "a stalled sensor leaves a gap");
        history.Advance(now.AddMinutes(3));
        Check(history.Values.Count == 0, "resume evicts old samples even without a new reading");
        Console.WriteLine("PASS: timestamped one-minute graphs and missing samples");
        DraftChecks();
        ChargeDraftChecks();
        // A publication from a previous step may land during the next thermal read.
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var store = new MemoryPolicyStore(new PolicyConfiguration
        {
            ManualFan = FanSetting.ForRpm(3600), FanControlOnBattery = false, IntervalSeconds = 10
        });
        var windows = new Windows { Mode = WindowsPowerMode.Balanced };
        var hw = new Firmware { Temp = 60 };
        bool? ac = true;
        using var engine = new PolicyEngine("test", store, windows, new SlowThermal(entered, release), hw, () => ac);
        engine.ApplyNow();
        var saved = store.Update(c => c with
        {
            LinkWindowsPowerMode = true,
            Rules = new Dictionary<WindowsPowerMode, ModeRule>
            {
                [WindowsPowerMode.Balanced] = new("Optimized", FanSetting.ForRpm(5200))
            }
        });
        var apply = Task.Run(engine.ApplyNow);
        try
        {
            Check(entered.Wait(3000), "second evaluation reached the slow thermal provider");
            Thread.Sleep(500);
            Check(store.ReadStatus()?.ConfigRevision != saved.Revision(), "a pending thermal read cannot acknowledge the next fan setting");
            Check(Task.Run(() => engine.Signal("test")).Wait(1000), "notification callbacks do not wait for firmware");
        }
        finally { release.Set(); }
        Check(apply.Wait(3000), "policy evaluation completes");
        Check(SpinWait.SpinUntil(() => store.ReadStatus() is { TargetRpm: 5200 } s && s.ConfigRevision == saved.Revision(), 3000),
            "the new revision includes its own target");
        var result = store.ReadStatus()!;
        ConfirmationChecks(saved, result);
        var edit = new FanEdit(saved, windows.Mode);
        Check(edit.Result(result) == FanApplyResult.Applied, "matching successful confirmation");
        Check(edit.Result(result with { FanError = "write rejected" }) == FanApplyResult.Failed, "fan error rejects confirmation");
        Check(edit.Result(result with { EffectiveFan = null }) == FanApplyResult.Unavailable, "missing fan controller");
        Check(edit.Result(result with { FanState = FanControlState.Bios, EffectiveFan = FanSetting.Auto }) == FanApplyResult.DeferredToBios, "battery policy deferred to BIOS");
        Check(edit.Result(result with { FanState = FanControlState.Critical }) == FanApplyResult.CriticalOverride, "critical override");
        Check(edit.Result(result with { FanState = FanControlState.HandbackPending }) == FanApplyResult.Failed, "pending handback cannot report success");
        Check(edit.Result(result with { WindowsMode = WindowsPowerMode.EnergySaver }) == FanApplyResult.InactiveMode, "the edited mode is no longer active");
        Check(edit.Result(result with { TargetRpm = 3600 }) == FanApplyResult.Pending, "stale fan target");
        var repeated = new FanEdit(store.Update(c => c), windows.Mode);
        Check(repeated.Result(result) == FanApplyResult.Pending, "identical successive saves need their own confirmation");

        foreach (var source in new bool?[] { false, true, true, null, false })
        {
            ac = source;
            hw.Ops.Clear();
            engine.Resumed();
            engine.Resumed();
            engine.ApplyNow();
            Check(hw.Ops.SequenceEqual(source == true ? ["Apply:5200:manual"] : new[] { "RestoreAuto" }),
                $"resume uses only fresh power inputs once (AC={source})");
        }
        ac = true;
        engine.Resumed();
        Check(SpinWait.SpinUntil(() => engine.FanState?.TargetRpm == 5200, 3000), "the worker reapplies after a real timer wake");
        hw.RestoreFailures = 1;
        ac = false;
        engine.Resumed();
        engine.ApplyNow();
        Check(engine.FanState?.State == FanControlState.HandbackPending, "failed restore stays pending after resume");
        ac = true;
        hw.Ops.Clear();
        engine.Resumed();
        engine.ApplyNow();
        Check(hw.Ops.SequenceEqual(["RestoreAuto"]), "a subsequent wake honours the outstanding handback first");
        Console.WriteLine("PASS: atomic policy results, responsive callbacks and AC/battery/unknown resume transitions");
    }

    static void ConfirmationChecks(PolicyConfiguration saved, PolicyStatus result)
    {
        var store = new CountingStore(saved);
        var asked = result.UpdatedAt;
        store.WriteStatus(result with { UpdatedAt = asked.AddTicks(-1) });
        Check(PolicyConfirmation.WaitAsync(store, saved, asked, TimeSpan.Zero).Result == (null, false),
            "a pre-request status cannot confirm a save");
        using var host = new PolicyHost(store);
        using var cancel = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        var uiThread = Environment.CurrentManagedThreadId;
        int reader = 0;
        store.BeforeStatusRead = () => { reader = Environment.CurrentManagedThreadId; entered.Set(); };
        var pending = host.WaitForAppliedAsync(saved, asked, TimeSpan.FromSeconds(8), cancel.Token);
        Check(entered.Wait(3000) && reader != uiThread, "the first status query runs off the UI thread");
        cancel.Cancel();
        Check(Throws<OperationCanceledException>(() => pending.GetAwaiter().GetResult()), "closing a view cancels the wait");
        store.WriteStatus(result);
        Check(PolicyConfirmation.WaitAsync(store, saved, asked, TimeSpan.Zero).Result == (result, false),
            "a current result matches");
        var newer = store.Update(c => c);
        Check(PolicyConfirmation.WaitAsync(store, saved, asked, TimeSpan.Zero).Result == (null, true),
            "a newer save supersedes a matching late acknowledgement");
        Check(PolicyConfirmation.WaitAsync(store, newer, asked, TimeSpan.Zero).Result == (null, false),
            "a newer save cannot use the previous result");
        Console.WriteLine("PASS: shared UI and CLI confirmation, supersession, early reports and cancellation");
    }

    sealed class TraceCheck : System.Diagnostics.Tracing.EventListener
    {
        public List<int> Events { get; } = [];
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e) => Events.Add(e.EventId);
    }

    static void SharedReadChecks()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var bios = new PowerSettingsChecks.FakeBios();
        var fans = new FanControlChecks.FakeFanClient();
        var readers = 0;
        var session = new HardwareSession(new Windows(), () =>
        {
            readers++;
            started.Set();
            if (!release.Wait(3000)) throw new TimeoutException("test reader was not released");
            return new PowerSettings(bios);
        }, () => new FanController(fans));
        var first = session.RefreshAsync();
        Check(started.Wait(3000), "a slow read starts on a worker");
        var second = session.RefreshAsync();
        release.Set();
        var sample = first.GetAwaiter().GetResult();
        Check(first == second && session.RefreshAsync().Result == sample && readers == 1 && fans.Ops.SequenceEqual(["Probe", "ReadSpeeds"]),
            "tray, menu and window share one in-flight read and skip redundant warm-up");
        session.RefreshAsync(force: true).GetAwaiter().GetResult();
        Check(fans.Ops.Count(o => o == "Probe") == 1 && fans.Ops.Count == 3, "refresh uses known channels");
        session.ExecuteAsync(() => true).GetAwaiter().GetResult();
        Check(session.Last is null, "an edit invalidates the display snapshot");
        session.Invalidate();
        session.RefreshAsync().GetAwaiter().GetResult();
        Check(readers == 2 && fans.Ops.Count(o => o == "Probe") == 2, "resume and explicit retry rediscover capabilities");
        var calls = fans.Ops.Count;
        session.PollAsync(false).GetAwaiter().GetResult();
        Check(fans.Ops.Count == calls, "the panel can refresh Windows mode without fan reads");
        var poll = session.PollAsync(true).GetAwaiter().GetResult();
        Check(fans.Ops.Count == calls + 1 && poll.Fans?.Fans.Count == 2, "one visible-window poll reads both channels");
        using var changing = new ManualResetEventSlim();
        using var allowChange = new ManualResetEventSlim();
        var write = session.ExecuteAsync(() =>
        {
            changing.Set();
            if (!allowChange.Wait(3000)) throw new TimeoutException("test edit was not released");
            bios.Change(PowerSettings.ChargeModeAttr, "Standard");
            return true;
        });
        Check(changing.Wait(3000) && session.IsWriting, "an edit remains visible to the exit guard after a panel closes");
        var afterWrite = session.RefreshAsync();
        allowChange.Set();
        Check(write.GetAwaiter().GetResult() && !session.IsWriting && afterWrite.GetAwaiter().GetResult().Power.ChargeMode == "Standard",
            "reopening while a write is underway queues behind the edit");
        Console.WriteLine("PASS: shared refresh, warm reads and device cache invalidation");
    }

    public static void MenuChecks()
    {
        var uiThread = Environment.CurrentManagedThreadId;
        int reads = 0, synchronous = 0;
        var bios = new PowerSettingsChecks.FakeBios
        {
            BeforeRead = () =>
            {
                if (Environment.CurrentManagedThreadId == uiThread) Interlocked.Increment(ref synchronous);
                Interlocked.Increment(ref reads);
                Thread.Sleep(100);
            }
        };
        bios.Attributes[PowerSettings.ThermalModeAttr] = new(PowerSettings.ThermalModeAttr, "Thermal", "Optimized",
            "Optimized", false, ["Optimized", "Cool", "Quiet", "UltraPerformance"]);
        using var host = new PolicyHost(new MemoryPolicyStore());
        var windows = new Windows { Mode = WindowsPowerMode.Balanced };
        var hardware = new HardwareSession(windows, () => new PowerSettings(bios), () => new FanController(new FanControlChecks.FakeFanClient()));
        var actions = new QuickActions(host, windows) { Hardware = hardware };
        using var tray = new TrayIcon(actions, () => { }, () => { }, () => { }, dark: true, registerIcon: false);
        var times = new List<double>();
        for (int i = 0; i <= 30; i++)
        {
            // Force a fresh provider call even on repeat opens. Measure just the actual menu-opening work.
            var refresh = hardware.RefreshAsync(force: true);
            var clock = Stopwatch.StartNew();
            int count = tray.PrepareMenu();
            clock.Stop();
            if (i == 0) Check(!tray.ThermalEnabled, "no thermal action before capability discovery");
            Check(count >= 7, "the opening handler built the menu");
            refresh.GetAwaiter().GetResult();
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            if (i == 0) Console.WriteLine($"Menu first build {clock.Elapsed.TotalMilliseconds:F1} ms");
            else times.Add(clock.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        Check(synchronous == 0 && reads == 31, "opening the menu joins the background read and never reads firmware on the UI thread");
        tray.PrepareMenu();
        Check(tray.ThermalEnabled && reads == 31, "fresh thermal capabilities need no extra read");
        bios.AdminPasswordSet = true;
        hardware.Invalidate();
        tray.PrepareMenu();
        Check(!tray.ThermalEnabled, "invalidation disables the previous thermal choices");
        hardware.RefreshAsync().GetAwaiter().GetResult();
        tray.PrepareMenu();
        Check(!tray.ThermalEnabled && reads == 32 && synchronous == 0, "a protected BIOS keeps thermal writes disabled");
        Console.WriteLine($"PASS: hidden menu, simulated 100 ms provider, n=30, median {(times[14]+times[15])/2:F1} ms, p95 {times[28]:F1} ms, max {times[^1]:F1} ms");
    }

    static void ChargeDraftChecks()
    {
        var bios = new PowerSettingsChecks.FakeBios();
        var windows = new Windows { Mode = WindowsPowerMode.Balanced };
        using var host = new PolicyHost(new MemoryPolicyStore());
        var actions = new QuickActions(host, windows)
        {
            Hardware = new HardwareSession(windows, () => new PowerSettings(bios), () => new FanController(new FanControlChecks.FakeFanClient())),
            Identity = new(() => Task.FromResult((new DeviceInfo("Test", "1"), false)))
        };
        using var updates = new UpdateCoordinator();
        using var vm = new MainViewModel(actions, updates);
        vm.LoadAsync().GetAwaiter().GetResult();
        var original = vm.ChargeOptions[0];
        vm.RefreshOnActivationAsync().GetAwaiter().GetResult();
        Check(ReferenceEquals(original, vm.ChargeOptions[0]), "reactivating fresh Home retains existing controls");
        using (var flyout = new MainViewModel(actions, updates, quick: true))
        {
            Check(!flyout.CanEditCharging && flyout.Automation is null && flyout.AppTab is null, "a cached flyout initially guards writes and skips secondary models");
            var cached = flyout.ChargeOptions[0];
            flyout.LoadAsync().GetAwaiter().GetResult();
            Check(flyout.CanEditCharging && !flyout.NeedsFanRead && ReferenceEquals(cached, flyout.ChargeOptions[0]),
                "a fresh snapshot enables the existing controls without a second rebuild");
        }
        vm.ChargeOptions.Single(o => o.Value == PowerSettings.CustomChargeMode).IsSelected = true;
        vm.ChargeStop = 85;
        bios.Change(PowerSettings.ChargeStartAttr, "55");
        actions.Hardware.Invalidate();
        vm.LoadAsync().GetAwaiter().GetResult();
        Check(vm.IsCustomCharge && vm.ChargeStart == 55 && vm.ChargeStop == 85 && vm.CanApplyCustom && bios.Writes.Count == 0,
            "F5 retains the edited limit, incorporates the other limit and does not write");
        bios.FailAttribute = PowerSettings.ChargeStopAttr;
        vm.WriteChargeAsync().GetAwaiter().GetResult();
        Check(vm.CanApplyCustom && vm.ChargeStop == 85 && vm.ActiveCharge.Contains("80%") && vm.Notices.Count > 0,
            "partial failure reports actual firmware state and retains the remaining draft");
        bios.Change(PowerSettings.ChargeModeAttr, "Adaptive");
        actions.Hardware.Invalidate();
        vm.RefreshOnActivationAsync().GetAwaiter().GetResult();
        Check(vm.IsCustomCharge && vm.CanApplyCustom && vm.ChargeStop == 85 && bios.Writes.SequenceEqual([PowerSettings.ChargeModeAttr]),
            "external charge mode changes preserve unapplied edits without replaying a failed write");
        bios.FailAttribute = null;
        vm.WriteChargeAsync().GetAwaiter().GetResult();
        Check(!vm.HasChanges && vm.ActiveCharge.Contains("85%") && vm.Notices.Count == 0,
            "explicit retry verifies the draft and removes the error");
        var attr = bios.Attributes[PowerSettings.ChargeModeAttr];
        bios.Attributes.Remove(PowerSettings.ChargeModeAttr);
        actions.Hardware.Invalidate();
        vm.LoadAsync().GetAwaiter().GetResult();
        Check(!vm.CanEditCharging && vm.ChargeState.Text == "Previous reading", "a failed refresh cannot enable stale controls");
        bios.Attributes.Add(PowerSettings.ChargeModeAttr, attr);
        vm.RefreshOnActivationAsync().GetAwaiter().GetResult();
        Check(vm.CanEditCharging && vm.Notices.Count == 0, "activation retries an unsuccessful refresh");
        windows.Mode = WindowsPowerMode.BestPerformance;
        vm.RefreshOnActivationAsync().GetAwaiter().GetResult();
        Check(vm.ActiveWindowsPowerMode == WindowsPowerModeClient.Label(WindowsPowerMode.BestPerformance), "a mode change bypasses a fresh but obsolete snapshot");
        Console.WriteLine("PASS: Home charge drafts, F5, activation, partial failure and explicit retry");
    }

    static void DraftChecks()
    {
        var store = new CountingStore(PolicyConfiguration.Default);
        using var host = new PolicyHost(store);
        var vm = new AutomationViewModel(new QuickActions(host, new Windows { Mode = WindowsPowerMode.Balanced }));
        vm.Load([]);
        vm.SelectedCurve = "Balanced";
        vm.EditName = "Cooler";
        var points = vm.EditPoints.Select((p, i) => i == 0 ? p with { TempC = 51 } : p).ToArray();
        vm.EditPoints = points;
        store.Update(c => c with { IntervalSeconds = 7 });
        vm.Load([]);
        Check(vm.EditName == "Cooler" && vm.EditPoints.SequenceEqual(points) && vm.IsDirty, "reactivation preserves name and points");
        store.RejectEdits = true;
        foreach (var action in new Action[] { vm.SaveCurve, vm.NewCurve, vm.DeleteCurve })
        {
            action();
            vm.PendingSave.GetAwaiter().GetResult();
            Check(vm.StatusIsError && vm.CurveMessageIsError && vm.CurveMessage.Contains("rejected") &&
                vm.EditName == "Cooler" && vm.IsDirty && vm.SelectedCurve == "Balanced", "unsuccessful curve commands keep the draft and report failure");
        }
        store.RejectEdits = false;
        vm.EditName = "Balanced";
        store.Update(c => c with { Curves = c.Curves.Select(curve => curve.Name != "Balanced" ? curve :
            curve with { Points = curve.Points.Select((p, i) => i == 0 ? p with { TempC = 50 } : p).ToArray() }).ToArray() });
        vm.SaveCurve();
        vm.PendingSave.GetAwaiter().GetResult();
        Check(vm.CurveMessageIsError && vm.IsDirty && store.Read().FindCurve("Balanced")!.Points[0].TempC == 50, "concurrent edits are not overwritten");
        vm.Reload();
        Check(vm.CurveMessageIsError && vm.EditPoints[0].TempC == 51, "draft survives conflict detection");
        vm.EditName = "Cooler";
        vm.SaveCurve();
        vm.PendingSave.GetAwaiter().GetResult();
        Check(!vm.StatusIsError && !vm.IsDirty && store.Read().FindCurve("Cooler")!.Points[0].TempC == 51 &&
            store.Read().FindCurve("Balanced")!.Points[0].TempC == 50 && store.Read().IntervalSeconds == 7, "save a conflicted draft separately");
        vm.EditName = "Discard";
        vm.RevertCurve();
        Check(vm.EditName == "Cooler" && !vm.IsDirty, "explicit revert discards the draft");
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.BeforeEdit = () =>
        {
            entered.Set();
            if (!release.Wait(3000)) throw new IOException("test save never released");
        };
        vm.IntervalSeconds = 3;
        Check(entered.Wait(3000) && !vm.CanEdit && !vm.PendingSave.IsCompleted, "a slow policy save leaves the dispatcher free");
        vm.BatteryIntervalSeconds = 6;
        release.Set();
        vm.PendingSave.GetAwaiter().GetResult();
        Check(vm.CanEdit && store.Read() is { IntervalSeconds: 3, BatteryIntervalSeconds: 6 }, "queued changes persist in order");
        store.BeforeEdit = null;
        // The firmware did not advertise thermal choices. A fan edit must leave every mapped profile alone.
        var balanced = vm.Rules.Single(r => r.Mode == WindowsPowerMode.Balanced);
        balanced.Fan = balanced.FanChoices.Single(f => f.Label == "Quiet");
        vm.PendingSave.GetAwaiter().GetResult();
        Check(store.Read().Rules.All(p => p.Value.Thermal == PolicyConfiguration.DefaultRules[p.Key].Thermal),
            "editing fans preserves thermal mappings even if the BIOS currently exposes no profiles");
        vm.Load([new("Quiet", "Quiet", ""), new("Optimized", "Optimized", "")]);
        store.Update(c => PolicyEdits.WithFan(c with { LinkWindowsPowerMode = true }, FanSetting.ForCurve("Turbo"), WindowsPowerMode.Balanced).Config);
        balanced.Thermal = balanced.ThermalChoices.Single(t => t.Value == "Quiet");
        vm.PendingSave.GetAwaiter().GetResult();
        Check(store.Read().Rules[WindowsPowerMode.Balanced] == new ModeRule("Quiet", FanSetting.ForCurve("Turbo")),
            "a CLI edit to the other field of the same rule survives");
        var obsolete = balanced.FanChoices.Single(f => f.Label == "Cooler");
        store.Update(c => c with { Curves = c.Curves.Where(curve => curve.Name != "Cooler").ToArray() });
        balanced.Fan = obsolete;
        vm.PendingSave.GetAwaiter().GetResult();
        Check(vm.StatusIsError && balanced.Fan?.Setting == FanSetting.ForCurve("Turbo") &&
            Throws<InvalidDataException>(() => PolicyEdits.WithFan(store.Read(), obsolete.Setting, WindowsPowerMode.Balanced)),
            "a deleted curve cannot silently turn an active rule into BIOS auto");
        Console.WriteLine("PASS: curve drafts, save failures, concurrent edits, save as and revert");
    }

    sealed class SlowThermal(ManualResetEventSlim entered, ManualResetEventSlim release) : IThermalProfiles
    {
        public (string? Current, IReadOnlyList<string> Available) Read()
        {
            entered.Set();
            if (!release.Wait(8000)) throw new TimeoutException("test provider was not released");
            return ("Optimized", ["Optimized"]);
        }
        public void Set(string value) => throw new Exception("unexpected thermal write");
    }

    // ---- 1: unconfirmed handback

    static void HandbackChecks()
    {
        var hw = new Firmware { Temp = 60 };
        var loop = new FanCurveLoop(hw, (_, _) => { });
        loop.Apply(FanSetting.ForRpm(5200), null, 2);
        Check(hw.Manual, "fixed speed puts the fake firmware in manual mode");

        hw.RestoreFailures = 1;
        loop.Apply(FanSetting.Auto, null, 2);
        Check(hw.Manual && loop.State.State == FanControlState.HandbackPending && loop.State.LastError is not null,
            "a rejected restore is reported as pending, not as BIOS control");
        Check(loop.NextDue is { } due && due <= TimeSpan.FromSeconds(FanCurveLoop.MaxRetrySeconds), "the loop keeps running to retry, with a bounded interval");
        Check(loop.MayOwnFans, "the loop still counts as owning the fans");

        loop.StepNow();
        Check(!hw.Manual && loop.State.State == FanControlState.Bios && loop.State.LastError is null, "the retry returns the fans to the BIOS");
        Check(loop.NextDue is null, "once confirmed, BIOS auto stops polling");
        var writes = hw.Ops.Count;
        loop.Apply(FanSetting.Auto, null, 2);
        Check(hw.Ops.Count == writes, "no further writes once the handback is confirmed");

        // A failed speed write whose own rollback also failed: the firmware state is unknown until a restore succeeds.
        hw.Ops.Clear();
        loop.Apply(FanSetting.ForRpm(5000), null, 2);
        hw.Fail = true;
        hw.RollbackFails = true;
        hw.RestoreFailures = 1;
        loop.Apply(FanSetting.ForRpm(6000), null, 2);
        Check(hw.Manual && loop.State.State == FanControlState.HandbackPending, "write and rollback failures leave a pending handback");
        hw.Fail = false;
        loop.Dispose();
        Check(!hw.Manual && hw.Ops[^1] == "RestoreAuto", "dispose completes a pending handback");

        // Dispose while the restore keeps failing still tries once and does not throw.
        var stuck = new Firmware { Temp = 60 };
        var stuckLoop = new FanCurveLoop(stuck, (_, _) => { });
        stuckLoop.Apply(FanSetting.ForRpm(5200), null, 2);
        stuck.RestoreFailures = 10;
        stuckLoop.Apply(FanSetting.Auto, null, 2);
        var before = stuck.Ops.Count(o => o == "RestoreAuto");
        stuckLoop.Dispose();
        Check(stuck.Ops.Count(o => o == "RestoreAuto") == before + 1, "dispose attempts the outstanding handback");
    }

    // ---- 4: thermal error and fans

    static void ThermalErrorChecks()
    {
        var store = new MemoryPolicyStore(new PolicyConfiguration
        {
            LinkWindowsPowerMode = true,
            FanControlOnBattery = false,
            Rules = new Dictionary<WindowsPowerMode, ModeRule>
            {
                [WindowsPowerMode.BestPerformance] = new("UltraPerformance", FanSetting.ForRpm(5000)),
                [WindowsPowerMode.BestPowerEfficiency] = new("Quiet", FanSetting.Auto),
            },
        });
        var windows = new Windows { Mode = WindowsPowerMode.BestPerformance };
        var thermal = new Thermal();
        var hw = new Firmware { Temp = 60 };
        bool? ac = true;
        using var engine = new PolicyEngine("test", store, windows, thermal, hw, () => ac);
        engine.ApplyNow();
        Check(hw.Manual, "fixed speed on AC");

        thermal.Throw = true;
        windows.Mode = WindowsPowerMode.BestPowerEfficiency;
        ac = false;
        engine.ApplyNow();
        Check(!hw.Manual && engine.FanState?.Setting == FanSetting.Auto, "unplugging returns the fans to the BIOS although the thermal write failed");
        Thread.Sleep(400); // Status is published off-thread.
        Check(store.ReadStatus()?.LastError?.Contains("simulated", StringComparison.Ordinal) == true, "the thermal error stays visible in status");
        Check(store.ReadStatus()!.ResultFor(FanSetting.Auto, windows.Mode) == FanApplyResult.Applied,
            "the failed thermal operation does not misreport a successful fan handback");
    }

    // ---- 5: stalled sensor

    static void StalledSensorChecks()
    {
        using var release = new ManualResetEventSlim();
        var hw = new Firmware { Temp = 60, BlockReads = release };
        var loop = new FanCurveLoop(hw, (_, _) => { }, readTimeout: TimeSpan.FromMilliseconds(150));
        var watch = Stopwatch.StartNew();
        loop.Apply(FanSetting.ForRpm(5200), null, 2);
        Check(watch.Elapsed < TimeSpan.FromSeconds(2), "a stalled read returns within its deadline");
        Check(loop.State.LastError?.Contains("timed out", StringComparison.Ordinal) == true, "the stall is reported");
        loop.StepNow();
        loop.StepNow();
        Check(hw.ReadsStarted == 1, "no second read starts while the first is still running");
        Check(loop.State.State is FanControlState.SafetyBios or FanControlState.Bios, "three missing readings leave the BIOS in control");
        watch.Restart();
        loop.Dispose();
        Check(watch.Elapsed < TimeSpan.FromSeconds(2), "shutdown does not wait for the stalled read");
        release.Set();
    }

    // ---- 3: ownership

    static void IsolatedHandoverChecks()
    {
        var name = $@"Local\XpsManager.Tests.{Guid.NewGuid():N}";
        Mutex CreateMutex() => new(false, name);
        using var request = new EventWaitHandle(false, EventResetMode.ManualReset);
        var firmware = new Firmware { Temp = 60 };
        var store = new MemoryPolicyStore(new PolicyConfiguration { ManualFan = FanSetting.ForRpm(4000) });
        var windows = new Windows { Mode = WindowsPowerMode.Balanced };
        using var app = FanOwnership.TryAcquire(TimeSpan.Zero, CreateMutex) ?? throw new Exception("isolated app failed to acquire");
        using var outgoing = new PolicyEngine("app", store, windows, new Thermal(), firmware, () => true);
        outgoing.ApplyNow();
        Check(firmware.Manual && FanOwnership.TryAcquire(TimeSpan.Zero, CreateMutex) is null, "a second controller cannot take ownership");
        var wait = ThreadPool.RegisterWaitForSingleObject(request, (_, _) =>
        {
            outgoing.Dispose();
            app.Dispose();
        }, null, Timeout.Infinite, true);
        try
        {
            using var service = FanOwnership.TryAcquire(TimeSpan.FromSeconds(5), CreateMutex, request);
            Check(service is not null && !firmware.Manual && firmware.Ops.SequenceEqual(["Apply:4000:manual", "RestoreAuto"]),
                "ownership passes only after the old host has restored BIOS control");
            store.Update(c => c with { ManualFan = FanSetting.ForRpm(5200) });
            using var incoming = new PolicyEngine("service", store, windows, new Thermal(), firmware, () => true);
            incoming.ApplyNow();
            outgoing.Resumed();
            outgoing.ApplyNow();
            Check(firmware.Manual && firmware.Ops.Count == 3 && firmware.Ops[^1] == "Apply:5200:manual",
                "the outgoing controller ignores late resume signals");
            Check(SpinWait.SpinUntil(() => store.ReadStatus() is { Host: "service", TargetRpm: 5200 }, 3000),
                "only the new host acknowledges the new policy");
        }
        finally { wait.Unregister(null); }
        using var restarted = FanOwnership.TryAcquire(TimeSpan.Zero, CreateMutex);
        Check(restarted is not null && !firmware.Manual && firmware.Ops[^1] == "RestoreAuto",
            "service shutdown restores BIOS control and releases ownership for restart");
        Console.WriteLine("PASS: isolated Windows mutex, handover, stale callbacks and restart with simulated firmware");
    }

    static void OwnershipChecks()
    {
        using var app = FanOwnership.TryAcquire(TimeSpan.FromSeconds(2));
        Check(app is not null, "the first host takes ownership");
        Check(FanOwnership.TryAcquire(TimeSpan.Zero) is null, "a second host cannot take it while held");

        // The app hands over when the service asks, as PolicyHost does.
        var appOwner = app!;
        var wait = FanOwnership.OnReleaseRequested(() => appOwner.Dispose());
        using var service = FanOwnership.TryAcquire(TimeSpan.FromSeconds(5), askCurrentOwner: true);
        wait?.Unregister(null);
        Check(service is not null, "the service obtains ownership after asking the app to release it");
        Check(FanOwnership.Probe() == FanOwnerState.Held, "ownership is visible to other processes");
        service!.Dispose();
        Check(FanOwnership.Probe() == FanOwnerState.Free, "released ownership is free again");
    }

    static void HandOverChecks()
    {
        var firmware = new Firmware { Temp = 60 };
        var appOwner = FanOwnership.TryAcquire(TimeSpan.FromSeconds(2))!;
        var appLoop = new FanCurveLoop(firmware, (_, _) => { });
        appLoop.Apply(FanSetting.ForRpm(4000), null, 2);
        Check(firmware.Manual, "the app drives the shared controller");

        // PolicyHost's response to the service's request: dispose the engine (hand back), then release ownership.
        var wait = FanOwnership.OnReleaseRequested(() => { appLoop.Dispose(); appOwner.Dispose(); });
        using var serviceOwner = FanOwnership.TryAcquire(TimeSpan.FromSeconds(5), askCurrentOwner: true);
        wait?.Unregister(null);
        Check(serviceOwner is not null, "the service takes ownership");
        Check(!firmware.Manual && firmware.Ops[^1] == "RestoreAuto", "the app handed the fans back before the service wrote anything");

        var serviceLoop = new FanCurveLoop(firmware, (_, _) => { });
        serviceLoop.Apply(FanSetting.ForRpm(5200), null, 2);
        Check(firmware.Manual && firmware.Ops[^1] == "Apply:5200:manual", "the service re-establishes manual control itself");
        var count = firmware.Ops.Count;
        appLoop.Apply(FanSetting.ForRpm(3000), null, 2);
        appLoop.Dispose();
        Check(firmware.Ops.Count == count, "the outgoing app can no longer issue commands");
        serviceLoop.Dispose();
    }

    // ---- 6: signing

    static void SigningChecks()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var trusted = new[] { Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()) };
        var v = new Version(3, 1, 0);
        var sums = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  XpsManager.exe\n"u8.ToArray();
        var sig = ReleaseSigning.Sign(v, sums, key);
        Check(ReleaseSigning.Verify(v, sums, sig, trusted), "a release signed with the release key verifies");
        Check(!ReleaseSigning.Verify(v, sums, ReleaseSigning.Sign(v, sums, other), trusted), "another key is rejected");
        var tampered = (byte[])sums.Clone();
        tampered[0] = (byte)'f';
        Check(!ReleaseSigning.Verify(v, tampered, sig, trusted), "changed checksums are rejected");
        Check(!ReleaseSigning.Verify(new Version(3, 2, 0), sums, sig, trusted), "a signature cannot be replayed for another version");
        Check(!ReleaseSigning.Verify(v, sums, "not base64!", trusted), "a malformed signature is rejected");
        Check(!ReleaseSigning.Verify(v, sums, sig, []), "no compiled-in key, no trust");
        foreach (var compiled in ReleaseSigning.PublicKeys)
        {
            using var parsed = ECDsa.Create();
            parsed.ImportSubjectPublicKeyInfo(Convert.FromBase64String(compiled), out _);
            Check(parsed.KeySize == 256, "every compiled-in release key is an ECDSA P-256 public key");
        }

        GitHubRelease Release(params string[] assets) => new()
        {
            TagName = "v3.1.0",
            Assets = assets.Select(a => new GitHubAsset { Name = a, Url = $"https://github.com/{Updater.Repository}/releases/download/v3.1.0/{a}", Size = 1000 }).ToList(),
        };
        Check(Updater.Evaluate(Release("XpsManager.exe", "SHA256SUMS.txt"), InstallKind.Portable, new Version(3, 0, 0)) is null, "an unsigned release is not offered");
        Check(Updater.Evaluate(Release("XpsManager.exe", "SHA256SUMS.txt", ReleaseSigning.SignatureAsset), InstallKind.Portable, new Version(3, 0, 0)) is not null,
            "a signed release is offered");

        // Authenticode: a validly signed Microsoft runtime file passes; the same bytes with one change do not.
        var signedFile = Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll");
        Check(Authenticode.TrustedSigner(signedFile) is not null, "a validly signed file yields its signer");
        var copy = Path.Combine(Path.GetTempPath(), $"xpsm-tampered-{Guid.NewGuid():N}.dll");
        try
        {
            var bytes = File.ReadAllBytes(signedFile);
            bytes[bytes.Length / 2] ^= 0xFF;
            File.WriteAllBytes(copy, bytes);
            Check(Authenticode.TrustedSigner(copy) is null, "a tampered file with a copied certificate is rejected");
        }
        finally { File.Delete(copy); }
    }

    static void DownloadChecks()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string[] trusted = [Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())];
        var version = new Version(3, 2, 0);
        foreach (var name in new[] { "XpsManager-3.2.0-win-x64.msi", "XpsManager.exe" })
        {
            var payload = RandomNumberGenerator.GetBytes(4096);
            var sums = System.Text.Encoding.ASCII.GetBytes($"{Convert.ToHexStringLower(SHA256.HashData(payload))}  {name}\n");
            string Run(byte[] served, string signature, IReadOnlyList<string> keys)
            {
                var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"xpsm-dl-{Guid.NewGuid():N}"));
                try
                {
                    var files = new Dictionary<string, byte[]>
                    {
                        [name] = served,
                        ["SHA256SUMS.txt"] = sums,
                        [ReleaseSigning.SignatureAsset] = System.Text.Encoding.ASCII.GetBytes(signature),
                    };
                    using var http = new HttpClient(new FixtureHandler(files));
                    ReleaseAsset Asset(string n) => new(n, new Uri($"https://github.com/{Updater.Repository}/releases/download/v3.2.0/{n}"), files[n].Length);
                    var update = new AvailableUpdate(version, "v3.2.0", new Uri("https://github.com/"), "", Asset(name), Asset("SHA256SUMS.txt"), Asset(ReleaseSigning.SignatureAsset));
                    try
                    {
                        var verified = new Updater(http, keys, dir.FullName).DownloadAsync(update).GetAwaiter().GetResult();
                        using (verified.Check()) { }
                        return "installable";
                    }
                    catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
                    {
                        return Directory.EnumerateFiles(dir.FullName).Any() ? "refused, file left behind" : "refused";
                    }
                }
                finally { dir.Delete(recursive: true); }
            }
            var good = ReleaseSigning.Sign(version, sums, key);
            Check(Run(payload, good, trusted) == "installable", $"{name}: the trusted fixture verifies");
            Check(Run(payload, ReleaseSigning.Sign(version, sums, other), trusted) == "refused", $"{name}: a signature by another key is refused before download");
            Check(Run(payload, "", trusted) == "refused", $"{name}: an empty signature is refused");
            Check(Run(payload, ReleaseSigning.Sign(new Version(3, 1, 0), sums, key), trusted) == "refused", $"{name}: a signature for another version is refused");
            var tampered = (byte[])payload.Clone();
            tampered[0] ^= 1;
            Check(Run(tampered, good, trusted) == "refused", $"{name}: a payload that differs from its signed checksum is refused and deleted");
            Check(Run(payload, good, []) == "refused", $"{name}: with no trusted key nothing installs");
        }

        // Publisher pinning: when the running build is signed, an unsigned update is refused; the same publisher passes.
        var signed = Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "coreclr.dll");
        var unsigned = Path.Combine(Path.GetTempPath(), $"xpsm-unsigned-{Guid.NewGuid():N}.exe");
        File.WriteAllBytes(unsigned, RandomNumberGenerator.GetBytes(512));
        try
        {
            Check(Throws<InvalidDataException>(() => Updater.VerifyPublisher(unsigned, signed)), "a signed build refuses an unsigned update");
            Updater.VerifyPublisher(signed, signed);
            Updater.VerifyPublisher(unsigned, unsigned); // An unsigned build relies on the release signature alone.
        }
        finally { File.Delete(unsigned); }
    }

    sealed class FixtureHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            var name = Uri.UnescapeDataString(request.RequestUri!.Segments[^1]);
            return Task.FromResult(files.TryGetValue(name, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    // ---- 8: staging folders

    static void FolderChecks()
    {
        var open = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"xpsm-open-{Guid.NewGuid():N}"));
        try
        {
            var acl = open.GetAccessControl();
            acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                System.Security.AccessControl.FileSystemRights.Modify, System.Security.AccessControl.AccessControlType.Allow));
            open.SetAccessControl(acl);
            Check(!MachineData.IsProtected(open), "a folder Users can modify is not protected");
        }
        finally { open.Delete(); }

        if (!Elevated) return;
        var shut = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"xpsm-shut-{Guid.NewGuid():N}"));
        shut.Create(MachineData.ProtectedAcl());
        try { Check(MachineData.IsProtected(shut), "a folder only Administrators and SYSTEM can modify is protected"); }
        finally { shut.Delete(); }
    }

    // ---- Extras

    static void ExtraChecks()
    {
        var broken = new FanCurve("Holes", [new(50, 3000), null!, new(80, 6000)]);
        Check(broken.Validate() is not null, "a null curve point is an invalid curve, not an exception");
        var normalized = new PolicyConfiguration { Curves = [.. FanCurve.Presets, broken], ManualFan = FanSetting.ForCurve("Holes") }.Normalize();
        Check(normalized.FindCurve("Holes") is null && normalized.ManualFan == FanSetting.Auto, "a corrupted curve is dropped and its rule falls back to BIOS auto");

        // A window opened earlier holds an old copy; the CLI then changes another field.
        var store = new MemoryPolicyStore();
        store.Update(c => c with { IntervalSeconds = 5 });
        store.Update(c => c with { LinkWindowsPowerMode = true });
        var final = store.Read();
        Check(final.IntervalSeconds == 5 && final.LinkWindowsPowerMode, "independent edits both survive");
        Check(final.Revision() == PolicyConfiguration.Revision(final.ToJson()), "the revision fingerprint is stable");

        using var big = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[2 * 1024 * 1024]) };
        Check(Throws<InvalidDataException>(() => Updater.ReadLimitedAsync(big, 1024 * 1024).GetAwaiter().GetResult()), "oversized update metadata is refused");
        using var small = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100]) };
        Check(Updater.ReadLimitedAsync(small, 1024).GetAwaiter().GetResult().Length == 100, "metadata within the limit is read");

        var live = new TelemetryViewModel();
        var panel = live.Acquire(detailed: false);
        Check(live.IsSampling && !live.IsDetailed, "the quick panel samples battery only");
        var window = live.Acquire(detailed: false, () => true);
        Check(live.NeedsFans, "a visible main window enables fan sampling");
        Check(!live.IsDetailed, "Home does not start the detailed counters");
        window.SetDetailed(true);
        Check(live.IsDetailed, "Monitor turns the detailed counters on");
        window.Pause();
        Check(live.IsSampling && !live.IsDetailed && !live.NeedsFans, "a minimised window drops counters and fans while the panel keeps the basics");
        panel.Dispose();
        Check(!live.IsSampling, "nothing samples once no view is visible");
        window.Dispose();
        live.Dispose();
    }

    static void ServiceQueryChecks()
    {
        Check(!BackgroundService.Exists("XpsManagerNoSuchService"), "an absent service is not installed");
        Check(BackgroundService.Exists("Winmgmt"), "a running service exists");
        var stopped = System.ServiceProcess.ServiceController.GetServices()
            .FirstOrDefault(s => s.Status == System.ServiceProcess.ServiceControllerStatus.Stopped);
        if (stopped is not null) Check(BackgroundService.Exists(stopped.ServiceName), "a stopped service exists");
    }

    static void IdleStatusChecks()
    {
        var store = new CountingStore(new PolicyConfiguration { LinkWindowsPowerMode = false, ManualFan = FanSetting.Auto });
        var hw = new Firmware { Temp = 60 };
        using var engine = new PolicyEngine("test", store, new Windows { Mode = WindowsPowerMode.Balanced }, new Thermal(), hw, () => true);
        engine.ApplyNow();
        Thread.Sleep(600);
        var writes = store.StatusWrites;
        engine.ApplyNow();
        Thread.Sleep(1200);
        Check(writes == 1 && store.StatusWrites == 1, "one status write, then nothing while nothing changes");
        Check(hw.ReadsStarted == 0, "BIOS auto reads no sensors");
    }

    sealed class CountingStore(PolicyConfiguration config) : IPolicyStore
    {
        readonly MemoryPolicyStore _inner = new(config);
        public int StatusWrites;
        public bool RejectEdits;
        public Action? BeforeEdit;
        public Action? BeforeStatusRead;
        public PolicyConfiguration Read() => _inner.Read();
        public void Write(PolicyConfiguration c) => _inner.Write(c);
        public PolicyConfiguration Update(Func<PolicyConfiguration, PolicyConfiguration> edit)
        {
            BeforeEdit?.Invoke();
            return RejectEdits ? throw new IOException("rejected test edit") : _inner.Update(edit);
        }
        public PolicyStatus? ReadStatus() { BeforeStatusRead?.Invoke(); return _inner.ReadStatus(); }
        public void WriteStatus(PolicyStatus status) { Interlocked.Increment(ref StatusWrites); _inner.WriteStatus(status); }
    }

    static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
    }

    /// <summary>Fake EC: tracks whether automatic control is off, and can fail writes, rollbacks and restores.</summary>
    sealed class Firmware : IFanLoopHardware
    {
        int _reads;
        public int? Temp { get; set; }
        public bool Manual { get; private set; }
        public bool Fail { get; set; }
        public bool RollbackFails { get; set; }
        public int RestoreFailures { get; set; }
        public ManualResetEventSlim? BlockReads { get; set; }
        public int ReadsStarted => _reads;
        public List<string> Ops { get; } = [];

        public int? ReadCpuCelsius()
        {
            Interlocked.Increment(ref _reads);
            BlockReads?.Wait();
            return Temp;
        }

        public void ApplyRpm(int rpm, bool enterManual)
        {
            Ops.Add($"Apply:{rpm}:{(enterManual ? "manual" : "update")}");
            if (enterManual) Manual = true;
            if (!Fail) return;
            if (!RollbackFails) Manual = false; // FanController's own rollback
            throw new BiosException("simulated SMM failure");
        }

        public void RestoreAuto()
        {
            Ops.Add("RestoreAuto");
            if (RestoreFailures > 0)
            {
                RestoreFailures--;
                throw new BiosException("simulated restore failure");
            }
            Manual = false;
        }
    }

    sealed class Windows : IWindowsPowerModeClient
    {
        public WindowsPowerMode? Mode { get; set; }
        public WindowsPowerMode? Read() => Mode;
        public WindowsPowerState ReadState() => new(Mode, WindowsPowerMode.BestPerformance, WindowsPowerMode.BestPowerEfficiency, true);
        public void Set(WindowsPowerMode mode) => Mode = mode;
    }

    sealed class Thermal : IThermalProfiles
    {
        public bool Throw { get; set; }
        public (string? Current, IReadOnlyList<string> Available) Read() => Throw
            ? throw new BiosException("simulated thermal provider failure")
            : ("Optimized", ["Optimized", "Quiet", "UltraPerformance"]);
        public void Set(string value) { if (Throw) throw new BiosException("simulated thermal write failure"); }
    }
}
