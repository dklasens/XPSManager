using System.Text.Json.Serialization;

namespace XpsManager.Core;

/// <param name="TempC">Dell EC CPU temperature, °C.</param>
/// <param name="Rpm">Target fan speed for both fans at that temperature.</param>
public sealed record FanCurvePoint(int TempC, int Rpm);

/// <summary>
/// A fan curve against the Dell EC CPU temperature. Below the first point the BIOS keeps automatic
/// control (so fans can idle or stop); from the first point up, speed is interpolated between points
/// and held at the last point's speed above it.
/// </summary>
public sealed record FanCurve(string Name, IReadOnlyList<FanCurvePoint> Points)
{
    public const int MinPoints = 2;
    public const int MaxPoints = 8;
    /// <summary>The lowest temperature a point may use.</summary>
    public const int MinTempC = 35;
    /// <summary>The highest temperature a point may use. At <see cref="FanCurveEngine.CriticalC"/> and above the fans always run at full speed.</summary>
    public const int MaxTempC = FanCurveEngine.CriticalC - 1;
    public const int MaxNameLength = 24;

    /// <summary>The first point's temperature: below it (minus hysteresis) the BIOS controls the fans.</summary>
    [JsonIgnore]
    public int StartC => Points.Count > 0 ? Points[0].TempC : MaxTempC;

    /// <summary>Null when the curve is valid; otherwise a message for the user.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > MaxNameLength)
            return $"Curve names must be 1–{MaxNameLength} characters.";
        if (Name.Any(char.IsControl))
            return "Curve names cannot contain control characters.";
        if (Points is null || Points.Count is < MinPoints or > MaxPoints)
            return $"A curve needs {MinPoints}–{MaxPoints} points.";
        for (var i = 0; i < Points.Count; i++)
        {
            if (Points[i] is not { } p)
                return "A curve point is missing.";
            if (p.TempC is < MinTempC or > MaxTempC)
                return $"Point temperatures must be {MinTempC}–{MaxTempC} °C.";
            if (p.Rpm is < FanController.MinTargetRpm or > FanController.MaxTargetRpm)
                return $"Point speeds must be {FanController.MinTargetRpm:N0}–{FanController.MaxTargetRpm:N0} RPM.";
            if (p.Rpm % FanController.TargetRpmStep != 0)
                return $"Point speeds must be multiples of {FanController.TargetRpmStep} RPM.";
            if (i > 0 && p.TempC <= Points[i - 1].TempC)
                return "Each point must be hotter than the one before it.";
            if (i > 0 && p.Rpm < Points[i - 1].Rpm)
                return "Fan speed cannot fall as temperature rises.";
        }
        return null;
    }

    /// <summary>Target RPM at <paramref name="tempC"/>, snapped to the RPM step; null below the first point.</summary>
    public int? Evaluate(double tempC)
    {
        if (Points.Count == 0 || tempC < Points[0].TempC) return null;
        var last = Points[^1];
        if (tempC >= last.TempC) return last.Rpm;
        for (var i = 1; i < Points.Count; i++)
        {
            var (a, b) = (Points[i - 1], Points[i]);
            if (tempC > b.TempC) continue;
            var t = (tempC - a.TempC) / (b.TempC - a.TempC);
            return Snap(a.Rpm + t * (b.Rpm - a.Rpm));
        }
        return last.Rpm;
    }

    public static int Snap(double rpm) => Math.Clamp(
        (int)Math.Round(rpm / FanController.TargetRpmStep, MidpointRounding.AwayFromZero) * FanController.TargetRpmStep,
        FanController.MinTargetRpm, FanController.MaxTargetRpm);

    /// <summary>Starting points for user curves. Temperatures are the Dell EC CPU reading, which lags core DTS.</summary>
    public static IReadOnlyList<FanCurve> Presets { get; } =
    [
        new("Quiet", [new(60, 3000), new(68, 3600), new(76, 4600), new(83, 5800), new(88, 6800)]),
        new("Balanced", [new(52, 3000), new(62, 3800), new(70, 4800), new(78, 5800), new(85, 6800)]),
        new("Turbo", [new(45, 3400), new(55, 4400), new(65, 5400), new(74, 6200), new(80, 6800)]),
    ];
}

public enum FanSettingKind
{
    /// <summary>The BIOS controls the fans.</summary>
    Auto,
    /// <summary>XPS Manager follows a named <see cref="FanCurve"/>.</summary>
    Curve,
    /// <summary>XPS Manager holds a fixed speed.</summary>
    Fixed,
}

public sealed record FanSetting(FanSettingKind Kind, string? Curve = null, int? Rpm = null)
{
    public static FanSetting Auto { get; } = new(FanSettingKind.Auto);
    public static FanSetting ForCurve(string name) => new(FanSettingKind.Curve, name);
    public static FanSetting ForRpm(int rpm) => new(FanSettingKind.Fixed, null, FanCurve.Snap(rpm));

    [JsonIgnore]
    public string Label => Kind switch
    {
        FanSettingKind.Curve => Curve ?? "Curve",
        FanSettingKind.Fixed => $"Fixed {Rpm:N0} RPM",
        _ => "BIOS auto"
    };

    /// <summary>Returns a setting that can be applied with <paramref name="curves"/>: unknown curves and invalid speeds fall back to BIOS auto.</summary>
    public FanSetting Normalize(IReadOnlyList<FanCurve> curves) => Kind switch
    {
        FanSettingKind.Curve when curves.FirstOrDefault(c => string.Equals(c.Name, Curve, StringComparison.Ordinal)) is { } c => this with { Curve = c.Name, Rpm = null },
        FanSettingKind.Fixed when Rpm is >= FanController.MinTargetRpm and <= FanController.MaxTargetRpm => this with { Curve = null, Rpm = FanCurve.Snap(Rpm.Value) },
        _ => Auto
    };
}
