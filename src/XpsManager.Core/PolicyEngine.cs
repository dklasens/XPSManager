using System.Runtime.InteropServices;

namespace XpsManager.Core;

/// <summary>Thermal-profile access used by <see cref="PolicyEngine"/>; replaced by fakes in tests.</summary>
public interface IThermalProfiles
{
    (string? Current, IReadOnlyList<string> Available) Read();
    void Set(string value);
}

public sealed class BiosThermalProfiles : IThermalProfiles
{
    PowerSettings? _settings;

    public (string? Current, IReadOnlyList<string> Available) Read()
    {
        _settings ??= new PowerSettings(new BiosClient());
        var state = _settings.Read();
        return (state.ThermalMode, state.AvailableThermalModes.Select(o => o.Value).ToArray());
    }

    public void Set(string value)
    {
        _settings ??= new PowerSettings(new BiosClient());
        _settings.SetThermalMode(value);
    }

    /// <summary>Reconnect to the WMI provider at the next call.</summary>
    public void Reset() => _settings = null;
}

/// <summary>
/// The background policy: follows the Windows power mode (the source of truth) and applies the matching
/// Dell thermal profile and fan behaviour. Event driven: Windows power-mode notifications, power-source
/// changes, resume and configuration changes. Hosted by the service, or by the app when no service runs.
/// </summary>
public sealed class PolicyEngine : IDisposable
{
    const int DebounceMs = 1500;
    const int FirstRetryMs = 15_000;
    const int MaxRetryMs = 300_000;

    readonly object _gate = new();
    readonly IPolicyStore _store;
    readonly IWindowsPowerModeClient _windows;
    readonly IThermalProfiles _thermal;
    readonly Func<bool?> _onAc;
    readonly FanCurveLoop? _fans;
    readonly string _hostName;
    readonly Timer _debounce;
    readonly EffectiveCallback _callback;
    IntPtr _registration;
    bool _disposed;
    bool _force;
    string _trigger = "started";
    (WindowsPowerMode? Mode, bool? Ac, string Config)? _lastInput;
    string? _appliedThermal;
    string? _lastError;
    WindowsPowerMode? _mode;
    bool? _ac;
    int _retryMs;
    volatile string? _appliedRevision;
    string? _loggedError;
    readonly object _statusGate = new();

    /// <param name="fanHardware">Null when fan writes are not permitted on this machine.</param>
    public PolicyEngine(string hostName, IPolicyStore store, IWindowsPowerModeClient windows, IThermalProfiles thermal,
        IFanLoopHardware? fanHardware, Func<bool?>? onAc = null)
    {
        _hostName = hostName;
        _store = store;
        _windows = windows;
        _thermal = thermal;
        _onAc = onAc ?? (() => SystemInfo.Power().OnAc);
        _fans = fanHardware is null ? null : new FanCurveLoop(fanHardware, AppLog.Write, _ => PublishStatusAsync());
        _debounce = new Timer(_ => ApplyNow());
        _callback = (_, _) => Signal("Windows power mode changed");
    }

    public bool FanControlAvailable => _fans is not null;
    public FanLoopState? FanState => _fans?.State;
    public FanLoopStats? FanStats => _fans?.Stats();

    /// <summary>Registers for Windows effective power mode notifications and applies the policy once.</summary>
    public void Start()
    {
        try
        {
            var result = PowerRegisterForEffectivePowerModeNotifications(2, _callback, IntPtr.Zero, out _registration);
            if (result != 0) AppLog.Error($"Could not subscribe to Windows power mode changes (0x{result:X8}); power-source events still apply.");
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException)
        {
            AppLog.Error("This Windows build has no power mode notifications; power-source events still apply.");
        }
        Signal(_trigger, force: true);
    }

    /// <summary>Queues a policy evaluation. Bursts of events collapse into one evaluation.</summary>
    public void Signal(string trigger, bool force = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _trigger = trigger;
            _force |= force;
            _debounce.Change(DebounceMs, Timeout.Infinite);
        }
    }

    /// <summary>After resume the EC has reset the fans to automatic control; re-apply immediately.</summary>
    public void Resumed()
    {
        _fans?.Reassert();
        Signal("resumed", force: true);
    }

    /// <summary>Evaluates the policy now (tests and the debounce timer).</summary>
    public void ApplyNow()
    {
        string? published = null;
        lock (_gate)
        {
            if (_disposed) return;
            var trigger = _trigger;
            var force = _force;
            _force = false;
            try
            {
                var config = _store.Read();
                var mode = _windows.Read();
                var ac = _onAc();
                var input = (mode, ac, config.ToJson());
                if (!force && _lastInput == input) return;
                if (_lastInput is { } previous && previous.Ac != ac && ac is not null)
                    trigger = ac == true ? "plugged in" : "unplugged";
                _lastInput = input;
                _appliedRevision = PolicyConfiguration.Revision(input.Item3);
                published = trigger;
                _mode = mode;
                _ac = ac;
                _lastError = null;

                // The thermal profile and the fans are independent: a rejected profile write (BIOS password, provider
                // failure) must not stop the fans from following their rule, for example back to BIOS auto on battery.
                Exception? thermalError = null;
                if (config.LinkWindowsPowerMode && mode is { } m && config.Rules.TryGetValue(m, out var rule))
                {
                    try { ApplyThermal(rule.Thermal, m, trigger); }
                    catch (Exception e) when (IsPolicyError(e)) { thermalError = e; }
                }

                ApplyFans(config, mode, ac);
                if (thermalError is not null) throw thermalError;
                _retryMs = 0;
                _loggedError = null;
            }
            catch (Exception e) when (IsPolicyError(e))
            {
                _lastInput = null; // A later event retries even if nothing changed.
                (_thermal as BiosThermalProfiles)?.Reset();
                _lastError = e.Message;
                if (_loggedError != e.Message) AppLog.Error($"Policy ({trigger}): {e.Message}");
                _loggedError = e.Message;
                published = trigger;
                // Retry on its own, backing off, rather than waiting for the next power event.
                _retryMs = _retryMs == 0 ? FirstRetryMs : Math.Min(_retryMs * 2, MaxRetryMs);
                _trigger = "retry";
                _force = true;
                _debounce.Change(_retryMs, Timeout.Infinite);
            }
        }
        if (published is not null) PublishStatusAsync(published);
    }

    static bool IsPolicyError(Exception e) => e is BiosException or InvalidDataException or UnauthorizedAccessException or IOException
        or System.Security.SecurityException or System.ComponentModel.Win32Exception or ArgumentException
        or System.Management.ManagementException or System.Runtime.InteropServices.COMException;

    void ApplyThermal(string? wanted, WindowsPowerMode mode, string trigger)
    {
        if (wanted is null) return;
        var (current, available) = _thermal.Read();
        var target = PolicyConfiguration.ResolveThermal(wanted, available);
        if (target is null)
        {
            _lastError = $"This BIOS has no '{wanted}' thermal profile; {WindowsPowerModeClient.Label(mode)} left it unchanged.";
            AppLog.Error(_lastError);
            return;
        }
        _appliedThermal = target;
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase)) return;
        _thermal.Set(target);
        AppLog.Info($"Thermal profile {PowerSettings.ThermalModeLabel(target)} for {WindowsPowerModeClient.Label(mode)} ({trigger}).");
    }

    void ApplyFans(PolicyConfiguration config, WindowsPowerMode? mode, bool? ac)
    {
        if (_fans is null) return;
        var setting = config.FanFor(mode);
        if (ac == false && !config.FanControlOnBattery) setting = FanSetting.Auto;
        var interval = ac == false ? config.BatteryIntervalSeconds : config.IntervalSeconds;
        _fans.Apply(setting, config.FindCurve(setting.Curve), interval);
    }

    int _publishing;
    string? _publishTrigger;
    Timer? _publishTimer;

    /// <summary>
    /// Writes status off the caller's thread; the fan loop calls this while holding its own lock. A burst of changes
    /// within 250 ms becomes one registry write, and no thread waits in the meantime.
    /// </summary>
    void PublishStatusAsync(string? trigger = null)
    {
        if (trigger is not null) _publishTrigger = trigger;
        if (Interlocked.Exchange(ref _publishing, 1) == 1) return;
        var timer = _publishTimer ??= new Timer(_ => PublishStatus());
        try { timer.Change(250, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    void PublishStatus()
    {
        Interlocked.Exchange(ref _publishing, 0);
        try
        {
            lock (_statusGate)
            {
                if (_disposed) return;
                var fan = _fans?.State;
                var stats = _fans?.Stats();
                _store.WriteStatus(new PolicyStatus(_hostName, DateTimeOffset.Now, _mode, _ac, _appliedThermal,
                    fan?.Setting.Label ?? "Unavailable", fan?.State ?? FanControlState.Bios, fan?.TargetRpm, fan?.CpuTempC,
                    _publishTrigger, _lastError ?? fan?.LastError, stats, ConfigRevision(), _fans?.MayOwnFans ?? false));
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
    }

    /// <summary>Which saved configuration this status reflects, so a writer can tell when its edit has been applied.</summary>
    string? ConfigRevision() => _appliedRevision;

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _debounce.Dispose();
            _publishTimer?.Dispose();
        }
        // Unregister outside the gate: Windows waits for in-flight callbacks, which take the gate.
        if (_registration != IntPtr.Zero) PowerUnregisterFromEffectivePowerModeNotifications(_registration);
        _registration = IntPtr.Zero;
        _fans?.Dispose();
        GC.KeepAlive(_callback);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate void EffectiveCallback(int mode, IntPtr context);
    [DllImport("powrprof.dll")]
    static extern int PowerRegisterForEffectivePowerModeNotifications(uint version, EffectiveCallback callback, IntPtr context, out IntPtr registration);
    [DllImport("powrprof.dll")]
    static extern int PowerUnregisterFromEffectivePowerModeNotifications(IntPtr registration);
}

public static class PolicyEngineFactory
{
    /// <summary>
    /// Builds the engine for this machine. Fan writes are only wired up where <see cref="FanSupport"/> allows them and
    /// the host holds <see cref="FanOwnership"/>.
    /// </summary>
    public static PolicyEngine Create(string hostName, IPolicyStore store, bool ownsFans, out bool fanControl)
    {
        var allowUnverified = false;
        try { allowUnverified = store.Read().AllowUnverifiedFanControl; }
        catch (InvalidDataException) { }
        fanControl = ownsFans && FanSupport.CanWrite(SystemInfo.CurrentDevice, allowUnverified);
        var fans = fanControl ? new DellFanLoopHardware(new FanController(new DellFanClient())) : null;
        return new PolicyEngine(hostName, store, new WindowsPowerModeClient(), new BiosThermalProfiles(), fans);
    }
}
