using System.Diagnostics;

namespace XpsManager.Core;

/// <summary>Firmware access used by <see cref="FanCurveLoop"/>; replaced by fakes in tests.</summary>
public interface IFanLoopHardware
{
    int? ReadCpuCelsius();
    void ApplyRpm(int rpm, bool enterManual);
    void RestoreAuto();
}

public sealed class DellFanLoopHardware(FanController fans) : IFanLoopHardware
{
    public int? ReadCpuCelsius() => ThermalSensors.ReadCpuCelsius();
    public void ApplyRpm(int rpm, bool enterManual) => fans.ApplyRpm(rpm, enterManual);
    public void RestoreAuto() => fans.RestoreAuto();
}

public sealed record FanLoopState(FanSetting Setting, FanControlState State, int? TargetRpm, int? CpuTempC, string? Reason, string? LastError);
internal sealed record FanLoopSnapshot(FanLoopState State, FanLoopStats? Stats, bool MayOwnFans);

/// <summary>
/// Runs <see cref="FanCurveEngine"/> on a timer. The timer only runs while a curve or fixed speed is active, or while a
/// return to BIOS control is still unconfirmed; with BIOS auto there is no polling at all. Each sample is scheduled after
/// the previous one finishes, and a sensor read that does not return in time counts as a missing reading.
/// </summary>
public sealed class FanCurveLoop : IDisposable
{
    const int StatsWindow = 300;
    /// <summary>Longest wait between attempts to return the fans to the BIOS after a failure.</summary>
    public const int MaxRetrySeconds = 30;
    public static readonly TimeSpan DefaultReadTimeout = TimeSpan.FromSeconds(5);

    readonly object _gate = new();
    readonly IFanLoopHardware _hardware;
    readonly Action<string, bool> _log;
    readonly FanCurveEngine _engine = new();
    readonly Timer _timer;
    readonly Queue<double> _durations = new();
    readonly Action<FanLoopState>? _changed;
    readonly TimeSpan _readTimeout;
    Task<int?>? _read;
    int _intervalSeconds = 2;
    int _handbackRetries;
    bool _running;
    bool _disposed;
    int _writes;
    volatile FanLoopSnapshot _snapshot = new(new(FanSetting.Auto, FanControlState.Bios, null, null, null, null), null, false);
    int _resumeGeneration;
    int _activeGeneration;
    TimeSpan _cpuStart;
    long _cpuStartTicks;

    public FanCurveLoop(IFanLoopHardware hardware, Action<string, bool> log, Action<FanLoopState>? changed = null, TimeSpan? readTimeout = null)
    {
        _hardware = hardware;
        _log = log;
        _changed = changed;
        _readTimeout = readTimeout ?? DefaultReadTimeout;
        _timer = new Timer(_ => Tick());
    }

    internal FanLoopSnapshot Snapshot => _snapshot;
    public FanLoopState State => _snapshot.State;

    /// <summary>True while this loop may have the fans under manual control, including an unconfirmed handback.</summary>
    public bool MayOwnFans => _snapshot.MayOwnFans;

    // Power callbacks must not wait for a sensor read. Suppress old timer steps until fresh inputs arrive.
    internal int InvalidateForResume() => Interlocked.Increment(ref _resumeGeneration);

    /// <summary>Delay before the next scheduled step, or null when the loop is idle (for tests).</summary>
    public TimeSpan? NextDue { get; private set; }

    /// <summary>Selects the behaviour and runs one step immediately.</summary>
    public void Apply(FanSetting setting, FanCurve? curve, int intervalSeconds, int generation = 0)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (generation != Volatile.Read(ref _resumeGeneration)) return;
            if (_activeGeneration != generation)
            {
                _activeGeneration = generation;
                _engine.Invalidate();
            }
            var previous = _engine.Setting;
            _engine.Configure(setting, curve);
            if (_engine.Setting != previous)
                _log($"Fan control: {_engine.Setting.Label}.", false);
            if (intervalSeconds != _intervalSeconds) ResetStats();
            _intervalSeconds = Math.Clamp(intervalSeconds, PolicyConfiguration.MinIntervalSeconds, PolicyConfiguration.MaxIntervalSeconds);
            StepLocked();
            Schedule();
        }
    }

    /// <summary>After resume from sleep the EC is back on automatic control; re-enter manual mode on the next step.</summary>
    public void Reassert()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _engine.Invalidate();
            StepLocked();
            Schedule();
        }
    }

    /// <summary>Runs the step the timer would run next (tests).</summary>
    public void StepNow() => Tick();

    public FanLoopStats? Stats() => _snapshot.Stats;

    FanLoopStats? MeasureStats()
    {
        if (_durations.Count == 0) return null;
        var sorted = _durations.Order().ToArray();
        double Percentile(double p) => sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];
        double? cpu = null;
        var elapsed = Stopwatch.GetElapsedTime(_cpuStartTicks);
        if (elapsed.TotalSeconds >= 5)
        {
            using var process = Process.GetCurrentProcess();
            cpu = (process.TotalProcessorTime - _cpuStart).TotalMilliseconds / elapsed.TotalMilliseconds * 100;
        }
        return new FanLoopStats(_intervalSeconds, sorted.Length, Percentile(0.5), Percentile(0.95), sorted[^1], cpu, _writes);
    }

    // One-shot: the next sample is scheduled only after this one has finished, so callbacks never pile up.
    void Schedule()
    {
        var pending = _engine.HandbackPending;
        var needsLoop = pending || _engine.Setting.Kind != FanSettingKind.Auto;
        if (needsLoop && !_running)
        {
            ResetStats();
            _running = true;
        }
        else if (!needsLoop) _running = false;
        if (!pending) _handbackRetries = 0;
        TimeSpan? due = !needsLoop ? null
            : pending ? TimeSpan.FromSeconds(Math.Min(MaxRetrySeconds, _intervalSeconds << Math.Min(_handbackRetries++, 4)))
            : TimeSpan.FromSeconds(_intervalSeconds);
        NextDue = due;
        _timer.Change(due ?? Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    void ResetStats()
    {
        _durations.Clear();
        _writes = 0;
        using var process = Process.GetCurrentProcess();
        _cpuStart = process.TotalProcessorTime;
        _cpuStartTicks = Stopwatch.GetTimestamp();
    }

    void Tick()
    {
        lock (_gate)
        {
            if (_disposed || !_running || _activeGeneration != Volatile.Read(ref _resumeGeneration)) return;
            StepLocked();
            Schedule();
        }
    }

    void StepLocked()
    {
        var started = Stopwatch.GetTimestamp();
        int? temp = null;
        string? error = null;
        if (_engine.Setting.Kind != FanSettingKind.Auto && !_engine.HandbackPending)
            temp = ReadTemperature(ref error);

        if (_activeGeneration != Volatile.Read(ref _resumeGeneration)) return;
        var decision = _engine.Step(temp);
        try
        {
            switch (decision.Command.Kind)
            {
                case FanCommandKind.SetRpm:
                    _hardware.ApplyRpm(decision.Command.Rpm, decision.Command.EnterManual);
                    _writes++;
                    break;
                case FanCommandKind.RestoreBios:
                    _hardware.RestoreAuto();
                    _writes++;
                    _engine.MarkBios();
                    if (decision.State == FanControlState.HandbackPending)
                        decision = decision with { State = FanControlState.Bios, Reason = null };
                    break;
            }
        }
        catch (Exception e) when (IsHardwareError(e))
        {
            // The firmware state is now unknown (the controller's own rollback may also have failed), so nothing is
            // reported as BIOS control until the firmware accepts a handback.
            error = e.Message;
            _engine.MarkHandbackFailed();
            if (decision.Command.Kind == FanCommandKind.SetRpm && TryRestore(ref error))
                decision = decision with { State = FanControlState.SafetyBios, TargetRpm = null, Reason = "fan write failed" };
            else
                decision = decision with { State = FanControlState.HandbackPending, TargetRpm = null, Reason = "the BIOS has not taken the fans back" };
        }

        if (_running) Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        var previous = State;
        var next = new FanLoopState(_engine.Setting, decision.State, decision.TargetRpm, temp, decision.Reason, error);
        var changedState = next.State != previous.State || next.Setting != previous.Setting || next.LastError != previous.LastError || next.Reason != previous.Reason;
        if (changedState)
        {
            if (next.State == FanControlState.Critical)
                _log($"Fans at full speed: {next.Reason ?? "EC CPU at 90 °C or above"}.", false);
            else if (previous.State == FanControlState.Critical && next.State is FanControlState.Curve or FanControlState.Fixed)
                _log("EC CPU back below 84 °C; following the fan setting again.", false);
            else if (next.State == FanControlState.HandbackPending)
                _log($"Could not return fans to BIOS control; retrying{(error is null ? "" : " (" + error + ")")}.", true);
            else if (next.State == FanControlState.SafetyBios)
                _log($"Fans returned to BIOS control: {next.Reason ?? "safety"}{(error is null ? "" : " (" + error + ")")}.", true);
            else if (error is not null)
                _log("Fan control error: " + error, true);
        }
        var notify = changedState || next.TargetRpm != previous.TargetRpm || next.CpuTempC != previous.CpuTempC;
        _snapshot = new(next, _engine.Setting.Kind == FanSettingKind.Auto ? null : MeasureStats(), _engine.IsManual || _engine.HandbackPending);
        if (notify) _changed?.Invoke(next);
    }

    bool TryRestore(ref string? error)
    {
        try
        {
            _hardware.RestoreAuto();
            _writes++;
            _engine.MarkBios();
            return true;
        }
        catch (Exception e) when (IsHardwareError(e))
        {
            error = $"{error}; handback failed: {e.Message}";
            return false;
        }
    }

    /// <summary>
    /// Reads on a worker with a deadline. A read that has not returned counts as missing, and no second read starts
    /// while it is still running, so a stalled provider advances the missing-reading rule instead of blocking the loop.
    /// </summary>
    int? ReadTemperature(ref string? error)
    {
        if (_read is { IsCompleted: false })
        {
            error = "the previous CPU temperature read has not returned";
            return null;
        }
        var read = _read = Task.Run(_hardware.ReadCpuCelsius);
        try
        {
            if (read.Wait(_readTimeout)) return read.Result;
            error = $"CPU temperature read timed out after {_readTimeout.TotalSeconds:0.#} s";
            return null;
        }
        catch (AggregateException e) when (e.InnerException is { } inner && IsHardwareError(inner))
        {
            error = inner.Message;
            return null;
        }
    }

    void Record(double ms)
    {
        _durations.Enqueue(ms);
        while (_durations.Count > StatsWindow) _durations.Dequeue();
    }

    static bool IsHardwareError(Exception e) => e is BiosException or UnauthorizedAccessException or IOException
        or System.Security.SecurityException or System.Management.ManagementException or System.Runtime.InteropServices.COMException
        or InvalidDataException or ArgumentException or TimeoutException;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_engine.IsManual || _engine.HandbackPending)
            {
                try
                {
                    _hardware.RestoreAuto();
                    _engine.MarkBios();
                    _log("Fans returned to BIOS control (fan control stopped).", false);
                }
                catch (Exception e) when (IsHardwareError(e)) { _log("Could not return fans to BIOS control: " + e.Message, true); }
            }
        }
        _timer.Dispose();
    }
}
