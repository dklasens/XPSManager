namespace XpsManager.Core;

public enum FanControlState
{
    /// <summary>The BIOS is controlling the fans because that is the selected setting, or the curve is below its start.</summary>
    Bios,
    /// <summary>XPS Manager is driving the fans from a curve.</summary>
    Curve,
    /// <summary>XPS Manager is holding a fixed speed.</summary>
    Fixed,
    /// <summary>The BIOS took over for safety: critical temperature or no trustworthy sensor reading.</summary>
    SafetyBios,
    /// <summary>XPS Manager asked the BIOS to take the fans back and the firmware has not accepted it yet; retrying.</summary>
    HandbackPending,
    /// <summary>The EC CPU reached <see cref="FanCurveEngine.CriticalC"/>: fans at full speed until it falls to <see cref="FanCurveEngine.CriticalReleaseC"/>.</summary>
    Critical,
}

public enum FanCommandKind { None, RestoreBios, SetRpm }

/// <param name="EnterManual">The fans are not yet in manual mode, so automatic control must be disabled first.</param>
public readonly record struct FanCommand(FanCommandKind Kind, int Rpm = 0, bool EnterManual = false)
{
    public static FanCommand None => default;
    public static FanCommand RestoreBios => new(FanCommandKind.RestoreBios);
}

public readonly record struct FanDecision(FanCommand Command, FanControlState State, int? TargetRpm, string? Reason = null);

/// <summary>
/// Pure fan-curve state machine: given the latest EC CPU temperature, decides whether to leave the BIOS in
/// control or which speed to request. It performs no I/O, so every safety rule here is unit-tested.
///
/// Safety rules, in priority order:
/// 1. At or above <see cref="CriticalC"/> the fans run at full speed (<see cref="FanController.MaxTargetRpm"/>), whatever the
///    curve or fixed speed says, until the reading falls to <see cref="CriticalReleaseC"/>; then the curve resumes, easing down.
///    (The BIOS's own fan behaviour follows the Dell thermal profile and can be slower than the curve, so it is not used here.)
/// 2. After <see cref="MaxSensorFailures"/> consecutive missing readings the BIOS takes over until readings return.
/// 3. Speeds stay within the controller's validated RPM range.
/// </summary>
public sealed class FanCurveEngine
{
    public const int CriticalC = 90;
    public const int CriticalReleaseC = 84;
    public const int HysteresisC = 3;
    public const int MaxSensorFailures = 3;
    /// <summary>Largest speed reduction per step, so fans settle gradually rather than surging.</summary>
    public const int RampDownPerStep = 300;
    /// <summary>Smaller changes are not sent, to avoid a stream of SMM writes for noise.</summary>
    public const int MinChange = 100;

    FanSetting _setting = FanSetting.Auto;
    FanCurve? _curve;
    bool _manual;           // We have put the fans into manual mode and not yet restored the BIOS.
    bool _biosConfirmed;    // We have issued (or know of) BIOS automatic control since the last reset.
    bool _critical;
    bool _handbackPending;  // A return to BIOS control failed: nothing else happens until one succeeds.
    int _failures;
    int? _lastRpm;

    public FanSetting Setting => _setting;
    public bool IsManual => _manual;
    public bool HandbackPending => _handbackPending;

    /// <summary>Selects what to follow. A curve setting requires the matching curve.</summary>
    public void Configure(FanSetting setting, FanCurve? curve)
    {
        if (setting.Kind == FanSettingKind.Curve && (curve is null || curve.Validate() is not null))
            setting = FanSetting.Auto;
        if (setting == _setting && Equals(curve, _curve)) return;
        _setting = setting;
        _curve = setting.Kind == FanSettingKind.Curve ? curve : null;
    }

    /// <summary>
    /// Forget what the firmware is doing. Call after resume from sleep or a service restart: the EC resets to
    /// automatic control on sleep, so the next step re-enters manual mode if the setting needs it.
    /// </summary>
    public void Invalidate()
    {
        if (_handbackPending) return; // Still owed a confirmed handback; sleep may not have reset the EC.
        _manual = false;
        _biosConfirmed = false;
        _lastRpm = null;
    }

    /// <summary>The firmware accepted a return to automatic control.</summary>
    public void MarkBios()
    {
        _manual = false;
        _biosConfirmed = true;
        _handbackPending = false;
        _lastRpm = null;
    }

    /// <summary>
    /// A write or a return to automatic control failed, so the firmware state is unknown. Until a handback is
    /// confirmed with <see cref="MarkBios"/>, every step asks for one, whatever the setting.
    /// </summary>
    public void MarkHandbackFailed()
    {
        _manual = true;
        _biosConfirmed = false;
        _handbackPending = true;
        _lastRpm = null;
    }

    /// <param name="tempC">Latest EC CPU temperature, or null if the read failed.</param>
    public FanDecision Step(double? tempC)
    {
        if (_handbackPending)
            return new FanDecision(FanCommand.RestoreBios, FanControlState.HandbackPending, null, "returning fans to BIOS control");

        if (_setting.Kind == FanSettingKind.Auto)
        {
            _failures = 0;
            _critical = false;
            return ToBios(FanControlState.Bios, null);
        }

        // Rule 2: the loop needs a trustworthy temperature even for a fixed speed, because rule 1 depends on it.
        if (tempC is not { } temp || double.IsNaN(temp) || temp is <= 0 or >= 125)
        {
            _failures++;
            if (_failures >= MaxSensorFailures)
                return ToBios(FanControlState.SafetyBios, "CPU temperature unavailable");
            // Hold the current state briefly; a single failed read is common during resume.
            return new FanDecision(FanCommand.None, _manual ? CurrentState : FanControlState.Bios, _lastRpm);
        }
        _failures = 0;

        // Rule 1: critical latch with its own hysteresis. Full speed, never slower than the BIOS would run.
        if (temp >= CriticalC) _critical = true;
        else if (_critical && temp <= CriticalReleaseC) _critical = false;
        if (_critical)
            return ToManual(FanController.MaxTargetRpm, FanControlState.Critical, allowRampDown: false) with { Reason = $"EC CPU at {temp:0} °C" };

        if (_setting.Kind == FanSettingKind.Fixed)
            return ToManual(FanCurve.Snap(_setting.Rpm ?? FanController.MinTargetRpm), FanControlState.Fixed, allowRampDown: false);

        var curve = _curve!;
        if (!_manual)
        {
            // Hand over from the BIOS at the first point.
            return curve.Evaluate(temp) is { } start
                ? ToManual(start, FanControlState.Curve, allowRampDown: false)
                : ToBios(FanControlState.Bios, null);
        }

        // Hand back below the first point minus hysteresis so a temperature hovering at the start doesn't flap.
        if (temp < curve.StartC - HysteresisC)
            return ToBios(FanControlState.Bios, null);

        var current = _lastRpm ?? FanController.MinTargetRpm;
        var up = curve.Evaluate(temp) ?? FanController.MinTargetRpm;
        // Falling: follow the curve as if it were a few degrees hotter, so a small dip doesn't drop the speed.
        var down = curve.Evaluate(temp + HysteresisC) ?? FanController.MinTargetRpm;
        var target = up > current ? up : down < current ? down : current;
        return ToManual(target, FanControlState.Curve, allowRampDown: true);
    }

    FanControlState CurrentState => _critical ? FanControlState.Critical
        : _setting.Kind == FanSettingKind.Fixed ? FanControlState.Fixed : FanControlState.Curve;

    FanDecision ToBios(FanControlState state, string? reason)
    {
        if (_manual || !_biosConfirmed)
        {
            _manual = false;
            _biosConfirmed = true;
            _lastRpm = null;
            return new FanDecision(FanCommand.RestoreBios, state, null, reason);
        }
        return new FanDecision(FanCommand.None, state, null, reason);
    }

    FanDecision ToManual(int target, FanControlState state, bool allowRampDown)
    {
        target = FanCurve.Snap(target);
        if (allowRampDown && _lastRpm is { } last && target < last)
            target = FanCurve.Snap(Math.Max(target, last - RampDownPerStep));

        if (!_manual)
        {
            _manual = true;
            _biosConfirmed = false;
            _lastRpm = target;
            return new FanDecision(new FanCommand(FanCommandKind.SetRpm, target, EnterManual: true), state, target);
        }
        if (_lastRpm is { } previous && Math.Abs(target - previous) < MinChange)
            return new FanDecision(FanCommand.None, state, previous);
        _lastRpm = target;
        return new FanDecision(new FanCommand(FanCommandKind.SetRpm, target), state, target);
    }
}
