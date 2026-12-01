using System.Text.Json;
using XpsManager.Core;

internal static class ChargeBoostChecks
{
    public static void Run()
    {
        var clock = new FakeClock();
        var bios = new FakeBios();
        var store = new MemoryStore();
        var power = new PowerSettings(bios);
        var boost = new ChargeBoost(power, store, clock);
        bios.BeforeWrite = () => Check(store.State is not null, "deadline persisted before firmware write");
        boost.Start();
        Check(bios.Mode == "Express" && store.State?.ExpiresAt == clock.Now.AddHours(24) && store.State.EffectiveReturnMode == "PrimAcUse",
            "ExpressCharge with 24-hour UTC deadline and saved PrimAcUse return mode");
        Reject(() => boost.Start());
        var deadline = store.State!.ExpiresAt;
        clock.Now = deadline.AddTicks(-1);
        boost.RestoreIfExpired();
        Check(bios.Writes == 1 && store.State is not null, "no early restoration");
        clock.Now = deadline;
        // New controller stands for service/app restart: the store alone drives recovery.
        new ChargeBoost(power, store, clock).RestoreIfExpired();
        Check(bios.Mode == "PrimAcUse" && store.State is null, "restores at expiry after restart");
        boost.RestoreIfExpired();
        Check(bios.Writes == 2, "completed timer is idempotent");

        // Saves and restores Custom or Adaptive mode, not only PrimAcUse.
        bios.Values = ["Express", "PrimAcUse", "Custom", "Adaptive"];
        bios.Mode = "Custom";
        boost.Start();
        Check(bios.Mode == "Express" && store.State?.EffectiveReturnMode == "Custom", "saves Custom as return mode");
        boost.ReturnNow();
        Check(bios.Mode == "Custom" && store.State is null, "early return restores Custom mode");
        boost.ReturnNow();

        bios.Mode = "Adaptive";
        boost.Start();
        clock.Now = clock.Now.AddHours(24);
        boost.RestoreIfExpired();
        Check(bios.Mode == "Adaptive" && store.State is null, "expiry restores Adaptive mode");

        // Reject starting while already in ExpressCharge.
        bios.Mode = "Express";
        var writesBeforeExpress = bios.Writes;
        Reject(() => boost.Start());
        Check(store.State is null && bios.Writes == writesBeforeExpress, "rejects starting timer when ExpressCharge is already active");

        // Legacy v2.1.0 JSON without ReturnMode falls back to PrimAcUse.
        var legacy = JsonSerializer.Deserialize<ChargeBoostState>("""{"ExpiresAt":"2026-11-15T00:00:00Z","Error":""}""")!;
        Check(legacy.EffectiveReturnMode == PowerSettings.PrimarilyAcChargeMode, "legacy JSON defaults ReturnMode to PrimAcUse");
        store.State = legacy;
        clock.Now = legacy.ExpiresAt;
        boost.RestoreIfExpired();
        Check(bios.Mode == "PrimAcUse" && store.State is null, "legacy timer restores PrimAcUse");

        // Admin password prevents starting before persisting.
        bios.AdminPasswordSet = true;
        var writesBeforePwd = bios.Writes;
        Reject(() => boost.Start());
        Check(store.State is null && bios.Writes == writesBeforePwd, "admin password rejected before persisting");
        bios.AdminPasswordSet = false;

        bios.Mode = "PrimAcUse";
        boost.Start();
        clock.Now = clock.Now.AddDays(2);
        bios.FailWrite = true;
        Reject(() => boost.RestoreIfExpired());
        Check(store.State is { Error.Length: > 0 } && bios.Mode == "Express", "failed overdue restoration retains deadline and error");
        bios.FailWrite = false;
        new ChargeBoost(power, store, clock).RestoreIfExpired();
        Check(bios.Mode == "PrimAcUse" && store.State is null, "retry after sleep/offline period succeeds");

        bios.IgnoreWrites = true;
        Reject(() => boost.Start());
        Check(store.State is { Error.Length: > 0 }, "failed start verification retains recovery intent");
        boost.ReturnNow(); // Already PrimAcUse; no write needed.
        Check(store.State is null, "can cancel failed start");
        bios.IgnoreWrites = false;

        store.FailWrite = true;
        var before = bios.Writes;
        Reject(() => boost.Start());
        Check(bios.Writes == before && bios.Mode == "PrimAcUse", "storage failure cannot enable ExpressCharge");
        store.FailWrite = false;

        bios.ReadOnly = true;
        Reject(() => boost.Start());
        Check(store.State is null && bios.Writes == before, "read-only mode rejected before persisting");
        bios.ReadOnly = false;
        bios.Values = ["PrimAcUse", "Standard"];
        Reject(() => boost.Start());
        Check(store.State is null && bios.Writes == before, "missing ExpressCharge rejected without Standard fallback");
        bios.Values = ["PrimAcUse", "Express"];

        boost.Start();
        bios.IgnoreWrites = true;
        Reject(() => boost.ReturnNow());
        Check(store.State is not null && bios.Mode == "Express", "ignored restore write retains recovery intent");
        bios.IgnoreWrites = false;
        store.FailWrite = true;
        Reject(() => boost.ReturnNow());
        Check(store.State is not null && bios.Mode == "PrimAcUse", "failed deadline cleanup retains retry after verified restoration");
        store.FailWrite = false;
        boost.ReturnNow();
        Check(store.State is null, "retry clears saved deadline without duplicate firmware write");

        MonitorBackoffChecks();
        Console.WriteLine("PASS: 24-hour ExpressCharge, previous-mode restore, restart/resume recovery, backoff and failure checks");
    }

    static void MonitorBackoffChecks()
    {
        var backoff = new ChargeBoostBackoff();
        Check(backoff.RecordFailure() == TimeSpan.FromSeconds(30), "backoff step 1 is 30s");
        Check(backoff.RecordFailure() == TimeSpan.FromMinutes(1), "backoff step 2 is 1m");
        Check(backoff.RecordFailure() == TimeSpan.FromMinutes(2), "backoff step 3 is 2m");
        Check(backoff.RecordFailure() == TimeSpan.FromMinutes(5), "backoff step 4 is 5m");
        Check(backoff.RecordFailure() == TimeSpan.FromMinutes(15), "backoff step 5 caps at 15m");
        Check(backoff.RecordFailure() == TimeSpan.FromMinutes(15), "backoff stays capped at 15m");
        backoff.Reset();
        Check(backoff.RecordFailure() == TimeSpan.FromSeconds(30), "backoff reset returns to 30s");

        var clock = new FakeClock();
        var store = new MemoryStore();
        var bios = new FakeBios { Mode = "Express" };
        int biosCreations = 0;
        var logs = new List<(string Message, bool Error)>();
        using var monitor = new ChargeBoostMonitor((msg, err) => logs.Add((msg, err)), store, () => { biosCreations++; return bios; }, clock);

        // No deadline or future deadline must not touch BIOS.
        Check(monitor.CheckOnce() == TimeSpan.FromSeconds(30) && biosCreations == 0, "idle monitor does not open BIOS");
        store.State = new ChargeBoostState(clock.Now.AddHours(1), "", "Custom");
        Check(monitor.CheckOnce() == TimeSpan.FromSeconds(30) && biosCreations == 0, "unexpired timer does not open BIOS");

        // Expired + failing escalates backoff and reconnects BIOS client on each retry.
        clock.Now = clock.Now.AddHours(2);
        bios.Values = ["Express", "Custom"];
        bios.FailWrite = true;
        Check(monitor.CheckOnce() == TimeSpan.FromSeconds(30), "first failure schedules 30s retry");
        Check(monitor.CheckOnce() == TimeSpan.FromMinutes(1), "second failure schedules 1m retry");
        Check(monitor.CheckOnce() == TimeSpan.FromMinutes(2), "third failure schedules 2m retry");
        Check(biosCreations == 3 && logs.Count == 3 && logs.All(l => l.Error), "failed retries drop cached BIOS client and log");

        // Signal resets backoff; recovery succeeds and reuses client on subsequent due timer.
        monitor.Signal();
        bios.FailWrite = false;
        Check(monitor.CheckOnce() == TimeSpan.FromSeconds(30), "successful restore returns to 30s cadence");
        Check(bios.Mode == "Custom" && store.State is null && biosCreations == 4, "monitor restores Custom mode and clears deadline");

        bios.Mode = "Express";
        store.State = new ChargeBoostState(clock.Now, "", "Custom");
        Check(monitor.CheckOnce() == TimeSpan.FromSeconds(30) && biosCreations == 4, "monitor reuses healthy BIOS client across successful restorations");
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new Exception("FAILED: " + message);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is BiosException or InvalidOperationException or System.IO.IOException) { return; }
        throw new Exception("FAILED: expected operation to fail");
    }

    sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 14, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    sealed class MemoryStore : IChargeBoostStore
    {
        public ChargeBoostState? State;
        public bool FailWrite;
        public ChargeBoostState? Read() => State;
        public void Write(ChargeBoostState? state)
        {
            if (FailWrite) throw new System.IO.IOException("Injected storage failure");
            State = state;
        }
    }

    sealed class FakeBios : IBiosClient
    {
        int _depth;
        public string Mode = "PrimAcUse";
        public bool ReadOnly, FailWrite, IgnoreWrites, AdminPasswordSet;
        public string[] Values = ["Express", "PrimAcUse"];
        public int Writes;
        public Action? BeforeWrite;
        public IDisposable EnterOperation() { _depth++; return new Scope(() => _depth--); }
        public bool IsAdminPasswordSet() => AdminPasswordSet;
        public IReadOnlyDictionary<string, BiosAttribute> ReadAttributes(IEnumerable<string> names)
        {
            Check(_depth > 0, "BIOS reads are coordinated");
            Check(names.SequenceEqual([PowerSettings.ChargeModeAttr]), "timer only reads charging mode");
            return new Dictionary<string, BiosAttribute>
            {
                [PowerSettings.ChargeModeAttr] = new(PowerSettings.ChargeModeAttr, "Charging", Mode, "PrimAcUse", ReadOnly, Values)
            };
        }
        public void SetAttribute(string name, string value)
        {
            Check(_depth > 0 && !ReadOnly, "writes are coordinated and writable");
            Check(name == PowerSettings.ChargeModeAttr, "never modifies thermal settings or custom thresholds");
            BeforeWrite?.Invoke();
            if (FailWrite) throw new BiosException("Injected firmware failure");
            Writes++;
            if (!IgnoreWrites) Mode = value;
        }
        sealed class Scope(Action release) : IDisposable { public void Dispose() => release(); }
    }
}
