namespace XpsManager.Core;

public sealed record TelemetrySample(DateTime At, BatterySnapshot Battery, PowerStatus Power)
{
    public static TelemetrySample Read() => new(DateTime.UtcNow, BatteryTelemetry.Read(), SystemInfo.Power());
}

/// <summary>
/// Smooths battery draw over about a minute so time-left doesn't jump with every spike, and totals
/// the energy drawn while discharging. Resets when the battery stops discharging or after a gap
/// (sleep, paused sampling).
/// </summary>
public sealed class BatteryEstimator
{
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan MinCoverage = TimeSpan.FromSeconds(60);
    static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(5);

    DateTime? _last;
    double? _averageW;
    TimeSpan _covered;

    /// <summary>Energy drawn from the battery since the app opened, in Wh.</summary>
    public double UsedWh { get; private set; }

    public double? AverageW => _covered >= MinCoverage ? _averageW : null;

    public void Add(DateTime at, BatterySnapshot battery)
    {
        var gap = _last is { } last ? at - last : TimeSpan.Zero;
        _last = at;
        if (battery.State != "Discharging" || battery.Watts is not { } signed)
        {
            (_averageW, _covered) = (null, TimeSpan.Zero);
            return;
        }
        var watts = Math.Abs(signed);
        if (_averageW is not { } average || gap > MaxGap)
        {
            (_averageW, _covered) = (watts, TimeSpan.Zero);
            return;
        }
        var alpha = 1 - Math.Exp(-gap.TotalSeconds / Window.TotalSeconds);
        _averageW = average + alpha * (watts - average);
        _covered += gap;
        UsedWh += watts * gap.TotalHours;
    }

    /// <summary>Remaining energy at the smoothed draw; null until there's enough data.</summary>
    public TimeSpan? TimeLeft(BatterySnapshot battery) =>
        AverageW is { } w && w > 0.5 && battery.RemainingWh is { } wh ? TimeSpan.FromHours(wh / w) : null;

    /// <summary>Rough time to full while charging. Charging slows near full, so treat as a lower bound.</summary>
    public static TimeSpan? TimeToFull(BatterySnapshot battery) =>
        battery.State == "Charging" && battery.Watts is { } w && w > 1 && battery.FullWh is { } full && battery.RemainingWh is { } now && full > now
            ? TimeSpan.FromHours((full - now) / w)
            : null;
}
