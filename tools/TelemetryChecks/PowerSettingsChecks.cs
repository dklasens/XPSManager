using XpsManager.Core;

internal static class PowerSettingsChecks
{
    public static void Run()
    {
        var bios = new FakeBios();
        var power = new PowerSettings(bios);
        var initial = power.Read();
        Check(initial.HasCharging && initial.HasCustomThresholds && !initial.AdminPasswordSet, "full BIOS capabilities");
        power.Apply(initial, initial.ToChange());
        Check(bios.Writes.Count == 0, "unchanged state causes no writes");
        Reject(() => power.Apply(initial, initial.ToChange() with { ChargeMode = "Invalid" }));
        Reject(() => power.Apply(initial, initial.ToChange() with { ChargeMode = "Custom", ChargeStart = 78, ChargeStop = 80 }));
        Check(bios.Writes.Count == 0, "validation precedes all writes");

        var higher = power.Apply(initial, initial.ToChange() with { ChargeMode = "Custom", ChargeStart = 85, ChargeStop = 95 });
        Check(string.Join(",", bios.Writes) == "PrimaryBattChargeCfg,CustomChargeStop,CustomChargeStart", "raise stop before raising start");
        bios.Writes.Clear();
        power.Apply(higher, higher.ToChange() with { ChargeStart = 50, ChargeStop = 60 });
        Check(string.Join(",", bios.Writes) == "CustomChargeStart,CustomChargeStop", "lower start before lowering stop");

        var stale = power.Read();
        bios.Change(PowerSettings.ChargeStartAttr, "52");
        bios.Writes.Clear();
        var merged = power.Apply(stale, stale.ToChange() with { ChargeStop = 70 });
        Check(merged.ChargeStart == 52 && bios.Writes.SequenceEqual([PowerSettings.ChargeStopAttr]), "preserve concurrent start threshold change");

        bios.Attributes[PowerSettings.ChargeStartAttr] = bios.Attributes[PowerSettings.ChargeStartAttr] with { IsReadOnly = true };
        var locked = power.Read();
        Reject(() => power.Apply(locked, locked.ToChange() with { ChargeStart = 55 }));

        var failing = new FakeBios { FailAttribute = PowerSettings.ChargeStopAttr };
        var failurePower = new PowerSettings(failing);
        var before = failurePower.Read();
        Reject(() => failurePower.Apply(before, before.ToChange() with { ChargeMode = "Custom", ChargeStop = 90 }));
        Check(failurePower.Read().ChargeMode == "Custom", "partial failure is not misreported as atomic rollback");
        Check(failing.Writes.SequenceEqual([PowerSettings.ChargeModeAttr]), "stop writing immediately on failure");

        var ignored = new FakeBios { IgnoreWrites = true };
        var ignoring = new PowerSettings(ignored);
        var original = ignoring.Read();
        Reject(() => ignoring.Apply(original, original.ToChange() with { ChargeMode = "Custom" }));

        // Graceful degradation when optional BIOS attributes are missing.
        var noThresholds = new FakeBios();
        noThresholds.Attributes.Remove(PowerSettings.ChargeStartAttr);
        noThresholds.Attributes.Remove(PowerSettings.ChargeStopAttr);
        var noThresholdPower = new PowerSettings(noThresholds);
        var ntState = noThresholdPower.Read();
        Check(ntState.HasCharging && !ntState.HasCustomThresholds, "missing thresholds degrades cleanly");
        Check(ntState.ChargeModes.All(o => o.Value != PowerSettings.CustomChargeMode), "Custom mode hidden without threshold attributes");
        Reject(() => noThresholdPower.Apply(ntState, ntState.ToChange() with { ChargeMode = "Custom", ChargeStart = 50, ChargeStop = 80 }));
        var ntUpdated = noThresholdPower.Apply(ntState, ntState.ToChange() with { ChargeMode = "PrimAcUse" });
        Check(ntUpdated.ChargeMode == "PrimAcUse", "battery policy works without custom thresholds");

        var express = noThresholdPower.Apply(ntUpdated, ntUpdated.ToChange() with { ChargeMode = "Express" });
        Check(express.ChargeMode == "Express" && noThresholds.Writes.SequenceEqual([PowerSettings.ChargeModeAttr, PowerSettings.ChargeModeAttr]), "persistent Primarily AC and ExpressCharge use only the charging-mode attribute");

        var emptyBios = new FakeBios();
        emptyBios.Attributes.Clear();
        Reject(() => new PowerSettings(emptyBios).Read());

        // BIOS administrator password lock detection.
        var pwdBios = new FakeBios { AdminPasswordSet = true };
        var pwdPower = new PowerSettings(pwdBios);
        var pwdState = pwdPower.Read();
        Check(pwdState.AdminPasswordSet, "admin password state surfaced on Read");
        pwdPower.Apply(pwdState, pwdState.ToChange());
        Check(pwdBios.Writes.Count == 0, "no-op Apply allowed even with admin password");
        Reject(() => pwdPower.Apply(pwdState, pwdState.ToChange() with { ChargeMode = "Custom" }));
        Check(pwdBios.Writes.Count == 0, "admin password blocks all firmware writes before SetAttribute");

        Console.WriteLine("PASS: BIOS validation, graceful degradation, admin password detection, read-only attributes, write ordering and failure checks");
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is ArgumentException or BiosException) { return; }
        throw new Exception("FAILED: unsafe/unsuccessful operation was accepted");
    }

    internal sealed class FakeBios : IBiosClient
    {
        int _depth;
        public string? FailAttribute { get; set; }
        public bool IgnoreWrites { get; init; }
        public bool AdminPasswordSet { get; set; }
        public Action? BeforeRead { get; init; }
        public List<string> Writes { get; } = [];
        public Dictionary<string, BiosAttribute> Attributes { get; } = new()
        {
            [PowerSettings.ChargeModeAttr] = new(PowerSettings.ChargeModeAttr, "Charging", "Adaptive", "Adaptive", false, ["Adaptive", "Standard", "Express", "PrimAcUse", "Custom"]),
            [PowerSettings.ChargeStartAttr] = new(PowerSettings.ChargeStartAttr, "Start", "50", "50", false, [], 50, 95),
            [PowerSettings.ChargeStopAttr] = new(PowerSettings.ChargeStopAttr, "Stop", "80", "80", false, [], 55, 100)
        };

        public IDisposable EnterOperation() { _depth++; return new Scope(() => _depth--); }
        public bool IsAdminPasswordSet() => AdminPasswordSet;
        public IReadOnlyDictionary<string, BiosAttribute> ReadAttributes(IEnumerable<string> names)
        {
            BeforeRead?.Invoke();
            Check(_depth > 0, "reads are coordinated");
            Check(names.All(n => n is PowerSettings.ChargeModeAttr or PowerSettings.ChargeStartAttr
                or PowerSettings.ChargeStopAttr or PowerSettings.ThermalModeAttr), "only managed BIOS attributes are requested");
            return names.Where(Attributes.ContainsKey).ToDictionary(n => n, n => Attributes[n]);
        }
        public void Change(string name, string value) => Attributes[name] = Attributes[name] with { CurrentValue = value };
        public void SetAttribute(string name, string value)
        {
            Check(_depth > 0, "writes are coordinated");
            if (name == FailAttribute) throw new BiosException("Injected firmware failure");
            Check(!Attributes[name].IsReadOnly, "never attempt a read-only write");
            if (name is PowerSettings.ChargeStartAttr or PowerSettings.ChargeStopAttr)
            {
                Check(Attributes[PowerSettings.ChargeModeAttr].CurrentValue == "Custom", "custom mode precedes threshold writes");
                var start = name == PowerSettings.ChargeStartAttr ? int.Parse(value) : int.Parse(Attributes[PowerSettings.ChargeStartAttr].CurrentValue);
                var stop = name == PowerSettings.ChargeStopAttr ? int.Parse(value) : int.Parse(Attributes[PowerSettings.ChargeStopAttr].CurrentValue);
                Check(stop - start >= 5, "every intermediate threshold pair is valid");
            }
            Writes.Add(name);
            if (!IgnoreWrites) Change(name, value);
        }
        sealed class Scope(Action release) : IDisposable { public void Dispose() => release(); }
    }
}
