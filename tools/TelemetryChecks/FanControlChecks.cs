using XpsManager.Core;

internal static class FanControlChecks
{
    public static void Run()
    {
        var client = new FakeFanClient();
        var controller = new FanController(client);

        var initial = controller.Read();
        Check(initial.IsSupported && initial.Mode == FanMode.Auto && initial.TargetRpm is null && initial.Fans.Count == 2 && initial.MaxNominalRpm == 4800, "fan discovery and initial read");
        Check(client.Ops.SequenceEqual(["Probe", "ReadSpeeds"]), "initial probe and read sequence");

        client.Ops.Clear();
        var custom = controller.SetCustomRpm(5500);
        Check(custom.IsSupported && custom.Mode == FanMode.Custom && custom.TargetRpm == 5500, "SetCustomRpm switches to Custom mode with target RPM");
        Check(client.Ops.SequenceEqual(["DisableAuto", "SetRpm:0=5500", "SetRpm:1=5500", "ReadSpeeds"]), "SetCustomRpm disables auto then sets every fan target RPM");

        // Out-of-range targets must be rejected before issuing any SMM command.
        client.Ops.Clear();
        Reject(() => controller.SetCustomRpm(FanController.MinTargetRpm - 1));
        Reject(() => controller.SetCustomRpm(FanController.MaxTargetRpm + 1));
        Reject(() => controller.SetCustomRpm(0));
        Reject(() => controller.SetCustomRpm(-100));
        Check(client.Ops.Count == 0, "out-of-range RPM rejected before SMM calls");

        client.Ops.Clear();
        var auto = controller.SetAuto();
        Check(auto.IsSupported && auto.Mode == FanMode.Auto && auto.TargetRpm is null, "SetAuto restores Auto mode");
        Check(client.Ops.SequenceEqual(["EnableAuto", "ReadSpeeds"]), "SetAuto sends EnableAuto");

        // Repeated SetAuto must still send EnableAuto (handles reopening the app after closing in Custom mode).
        client.Ops.Clear();
        controller.SetAuto();
        Check(client.Ops.SequenceEqual(["EnableAuto", "ReadSpeeds"]), "repeated SetAuto always restores BIOS auto control");

        // Partial SetCustomRpm failure must roll back to BIOS automatic control.
        var failing = new FakeFanClient { FailSetRpmIndex = 1 };
        var failingController = new FanController(failing);
        Reject(() => failingController.SetCustomRpm(6000));
        Check(failing.Ops.SequenceEqual(["Probe", "DisableAuto", "SetRpm:0=6000", "SetRpm:1=6000", "EnableAuto"]), "partial SetCustomRpm failure restores BIOS automatic control");

        // DisableAuto failure must not call SetFanRpm.
        var blocked = new FakeFanClient { FailDisableAuto = true };
        var blockedController = new FanController(blocked);
        Reject(() => blockedController.SetCustomRpm(6000));
        Check(blocked.Ops.SequenceEqual(["Probe", "DisableAuto"]), "failed DisableAuto stops before fan writes");

        // Unsupported firmware degrades cleanly on Read and blocks writes.
        var unsupported = new FakeFanClient { Supported = false };
        var unsupportedController = new FanController(unsupported);
        var degraded = unsupportedController.Read();
        Check(!degraded.IsSupported && degraded.Fans.Count == 0 && !string.IsNullOrEmpty(degraded.Note), "unsupported firmware degrades cleanly");
        Reject(() => unsupportedController.SetCustomRpm(5500));
        Reject(() => unsupportedController.SetAuto());
        Check(unsupported.Ops.All(op => op == "Probe"), "unsupported firmware performs no control writes");

        Console.WriteLine("PASS: fan control probe, Custom RPM/Auto transitions, bounds, rollback and unsupported firmware checks");
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is BiosException or ArgumentException) { return; }
        throw new Exception("FAILED: expected fan control failure was accepted");
    }

    internal sealed class FakeFanClient : IFanClient
    {
        int _depth;
        public bool Supported { get; init; } = true;
        public bool FailDisableAuto { get; init; }
        public int? FailSetRpmIndex { get; init; }
        public List<string> Ops { get; } = [];

        public IDisposable EnterOperation() { _depth++; return new Scope(() => _depth--); }

        public FanHardwareInfo Probe()
        {
            Check(_depth > 0, "probe is coordinated");
            Ops.Add("Probe");
            return Supported
                ? new FanHardwareInfo(true, [new FanChannelSpec(0, 4800), new FanChannelSpec(1, 4800)])
                : new FanHardwareInfo(false, [], "Dell diagnostic fan interface was not found on this machine.");
        }

        public IReadOnlyList<FanChannelReading> ReadSpeeds(IReadOnlyList<FanChannelSpec> channels)
        {
            Check(_depth > 0, "speed reads are coordinated");
            Ops.Add("ReadSpeeds");
            return channels.Select(c => new FanChannelReading(c.Index, 3750, c.MaxNominalRpm)).ToArray();
        }

        public void DisableAutoControl()
        {
            Check(_depth > 0, "DisableAuto is coordinated");
            Ops.Add("DisableAuto");
            if (FailDisableAuto) throw new BiosException("0x34a3 unsupported");
        }

        public void EnableAutoControl()
        {
            Check(_depth > 0, "EnableAuto is coordinated");
            Ops.Add("EnableAuto");
        }

        public void SetFanRpm(int fanIndex, int targetRpm)
        {
            Check(_depth > 0, "SetFanRpm is coordinated");
            Ops.Add($"SetRpm:{fanIndex}={targetRpm}");
            if (FailSetRpmIndex == fanIndex) throw new BiosException($"Rejected fan {fanIndex}");
        }

        sealed class Scope(Action release) : IDisposable { public void Dispose() => release(); }
    }
}
