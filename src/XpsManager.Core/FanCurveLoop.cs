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

/// <summary>
/// Runs <see cref="FanCurveEngine"/> on a timer. The timer only runs while a curve or fixed speed is active;
/// with BIOS auto there is no polling at all. Every exit path (dispose, errors, safety) returns the fans to the BIOS.
/// </summary>
public sealed class FanCurveLoop : IDisposable
{
    const int StatsWindow = 300;

    readonly object _gate = new();
    readonly IFanLoopHardware _hardware;
    readonly Action<string, bool> _log;
    readonly FanCurveEngine _engine = new();
    readonly Timer _timer;
    readonly Queue<double> _durations = new();
    readonly Action<FanLoopState>? _changed;
    int _intervalSeconds = 2;
    bool _running;
    bool _disposed;
    int _writes;
    FanLoopState _state = new(FanSetting.Auto, FanControlState.Bios, null, null, null, null);
    TimeSpan _cpuStart;
    long _cpuStartTicks;

    public FanCurveLoop(IFanLoopHardware hardware, Action<string, bool> log, Action<FanLoopState>? changed = null)
    {
        _hardware = hardware;
        _log = log;
        _changed = changed;
        _timer = new Timer(_ => Tick());
    }

    public FanLoopState State { get { lock (_gate) return _state; } }

    /// <summary>Selects the behaviour and runs one step immediately.</summary>
    public void Apply(FanSetting setting, FanCurve? curve, int intervalSeconds)
    {
        lock (_gate)
        {
            if (_disposed) return;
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

    public FanLoopStats? Stats()
    {
        lock (_gate)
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
    }

    void Schedule()
    {
        var needsLoop = _engine.Setting.Kind != FanSettingKind.Auto;
        if (needsLoop && !_running)
        {
            ResetStats();
            _running = true;
        }
        else if (!needsLoop) _running = false;
        _timer.Change(needsLoop ? TimeSpan.FromSeconds(_intervalSeconds) : Timeout.InfiniteTimeSpan,
            needsLoop ? TimeSpan.FromSeconds(_intervalSeconds) : Timeout.InfiniteTimeSpan);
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
            if (_disposed || !_running) return;
            StepLocked();
        }
    }

    void StepLocked()
    {
        var started = Stopwatch.GetTimestamp();
        int? temp = null;
        string? error = null;
        if (_engine.Setting.Kind != FanSettingKind.Auto)
        {
            try { temp = _hardware.ReadCpuCelsius(); }
            catch (Exception e) when (IsHardwareError(e)) { error = e.Message; }
        }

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
                    break;
            }
        }
        catch (Exception e) when (IsHardwareError(e))
        {
            // The controller already rolled back to BIOS control; make the engine re-enter manual next time.
            _engine.MarkBios();
            error = e.Message;
            decision = decision with { State = FanControlState.SafetyBios, TargetRpm = null, Reason = "fan write failed" };
        }

        if (_running) Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);

        var next = new FanLoopState(_engine.Setting, decision.State, decision.TargetRpm, temp ?? _state.CpuTempC, decision.Reason, error);
        var changedState = next.State != _state.State || next.Setting != _state.Setting || next.LastError != _state.LastError || next.Reason != _state.Reason;
        if (changedState)
        {
            if (next.State == FanControlState.SafetyBios)
                _log($"Fans returned to BIOS control: {next.Reason ?? "safety"}{(error is null ? "" : " (" + error + ")")}.", true);
            else if (error is not null)
                _log("Fan control error: " + error, true);
        }
        var notify = changedState || next.TargetRpm != _state.TargetRpm || next.CpuTempC != _state.CpuTempC;
        _state = next;
        if (notify) _changed?.Invoke(next);
    }

    void Record(double ms)
    {
        _durations.Enqueue(ms);
        while (_durations.Count > StatsWindow) _durations.Dequeue();
    }

    static bool IsHardwareError(Exception e) => e is BiosException or UnauthorizedAccessException or IOException
        or System.Security.SecurityException or System.Management.ManagementException or System.Runtime.InteropServices.COMException
        or InvalidDataException or ArgumentException;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _running = false;
            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            if (_engine.IsManual)
            {
                try
                {
                    _hardware.RestoreAuto();
                    _log("Fans returned to BIOS control (fan control stopped).", false);
                }
                catch (Exception e) when (IsHardwareError(e)) { _log("Could not return fans to BIOS control: " + e.Message, true); }
            }
        }
        _timer.Dispose();
    }
}
