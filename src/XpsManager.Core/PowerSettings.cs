using System.Globalization;

namespace XpsManager.Core;

public sealed record SettingOption(string Value, string Label, string Description);

/// <summary>The battery charging and thermal BIOS settings the app manages, as currently set.</summary>
public sealed record PowerState(
    string? ChargeMode,
    int? ChargeStart,
    int? ChargeStop,
    IReadOnlyList<SettingOption> ChargeModes,
    (int Min, int Max) ChargeStartRange,
    (int Min, int Max) ChargeStopRange,
    bool AdminPasswordSet = false,
    string? ThermalMode = null,
    IReadOnlyList<SettingOption>? ThermalModes = null)
{
    public IReadOnlyList<SettingOption> AvailableThermalModes => ThermalModes ?? [];
    public bool HasCharging => ChargeMode is not null && ChargeModes.Count > 0;
    public bool HasCustomThresholds => ChargeStart is not null && ChargeStop is not null;
    public bool HasThermal => ThermalMode is not null && AvailableThermalModes.Count > 0;
    public PowerChange ToChange() => new(ChargeMode, ChargeStart, ChargeStop);
}

public sealed record PowerChange(string? ChargeMode, int? ChargeStart, int? ChargeStop);

public sealed class PowerSettings(IBiosClient bios)
{
    public const string ChargeModeAttr = "PrimaryBattChargeCfg";
    public const string ChargeStartAttr = "CustomChargeStart";
    public const string ChargeStopAttr = "CustomChargeStop";
    public const string ThermalModeAttr = "ThermalManagement";
    public const string CustomChargeMode = "Custom";
    public const string AdminPasswordError = "A BIOS administrator password is set. Clear it in BIOS setup before changing settings in XPS Manager.";

    /// <summary>Dell requires the stop threshold to be at least this far above the start.</summary>
    public const int MinChargeGap = 5;

    static readonly SettingOption[] KnownChargeModes =
    [
        new("Adaptive", "Adaptive", "BIOS learns your usage and adjusts charging to suit."),
        new("Standard", "Standard", "Charges fully at a standard rate."),
        new("Express", "ExpressCharge", "Charges faster; more wear on the battery over time."),
        new("PrimAcUse", "Primarily AC use", "Holds a lower charge to extend life when mostly plugged in."),
        new(CustomChargeMode, "Custom", "You choose when charging starts and stops."),
    ];

    static readonly SettingOption[] KnownThermalModes =
    [
        new("Optimized", "Optimized", "Balanced performance, fan noise and temperature."),
        new("Cool", "Cool", "Cooler chassis with a gentler power ceiling."),
        new("Quiet", "Quiet", "Quieter fans with a lower sustained power limit."),
        new("UltraPerformance", "Ultra", "Maximum sustained power and cooling headroom."),
    ];

    public static string ChargeModeLabel(string value) =>
        KnownChargeModes.FirstOrDefault(k => k.Value == value)?.Label ?? value;

    public static string ThermalModeLabel(string value) =>
        KnownThermalModes.FirstOrDefault(k => string.Equals(k.Value, value, StringComparison.OrdinalIgnoreCase))?.Label ?? value;

    public PowerState Read()
    {
        using var operation = bios.EnterOperation();
        var attrs = bios.ReadAttributes([ChargeModeAttr, ChargeStartAttr, ChargeStopAttr, ThermalModeAttr]);
        if (!attrs.TryGetValue(ChargeModeAttr, out var charge))
            throw new BiosException("This BIOS does not expose a supported battery charging mode.");

        attrs.TryGetValue(ChargeStartAttr, out var start);
        attrs.TryGetValue(ChargeStopAttr, out var stop);
        attrs.TryGetValue(ThermalModeAttr, out var thermal);

        int? startValue = null, stopValue = null;
        var startRange = (0, 100);
        var stopRange = (0, 100);
        if (start is not null && stop is not null &&
            int.TryParse(start.CurrentValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStart) &&
            int.TryParse(stop.CurrentValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStop))
        {
            startValue = parsedStart;
            stopValue = parsedStop;
            startRange = start.IsReadOnly ? (parsedStart, parsedStart) : (start.Min ?? 0, start.Max ?? 100);
            stopRange = stop.IsReadOnly ? (parsedStop, parsedStop) : (stop.Min ?? 0, stop.Max ?? 100);
        }

        var chargeModes = OptionsFor(charge, KnownChargeModes);
        // Hide Custom mode when threshold attributes are missing, unless the BIOS is currently in Custom mode.
        if ((startValue is null || stopValue is null) && charge.CurrentValue != CustomChargeMode)
            chargeModes = chargeModes.Where(o => o.Value != CustomChargeMode).ToList();

        var thermalModes = thermal is not null ? OptionsFor(thermal, KnownThermalModes) : [];

        return new PowerState(
            ChargeMode: charge.CurrentValue,
            ChargeStart: startValue,
            ChargeStop: stopValue,
            ChargeModes: chargeModes,
            ChargeStartRange: startRange,
            ChargeStopRange: stopRange,
            AdminPasswordSet: bios.IsAdminPasswordSet(),
            ThermalMode: thermal?.CurrentValue,
            ThermalModes: thermalModes);
    }

    /// <summary>Writes the BIOS thermal management profile immediately and verifies the readback.</summary>
    public PowerState SetThermalMode(string mode)
    {
        using var operation = bios.EnterOperation();
        var current = Read();
        if (!current.HasThermal)
            throw new BiosException("This BIOS does not expose a supported thermal profile attribute.");

        var match = current.AvailableThermalModes.FirstOrDefault(o =>
            string.Equals(o.Value, mode, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            throw new ArgumentException($"Unsupported thermal profile '{mode}'.");

        if (string.Equals(current.ThermalMode, match.Value, StringComparison.Ordinal))
            return current;

        if (current.AdminPasswordSet)
            throw new BiosException(AdminPasswordError);

        bios.SetAttribute(ThermalModeAttr, match.Value);
        var after = Read();
        if (!string.Equals(after.ThermalMode, match.Value, StringComparison.Ordinal))
            throw new BiosException($"Verification failed. BIOS reports thermal profile {after.ThermalMode ?? "unavailable"}.");

        return after;
    }

    /// <summary>Writes only what differs from <paramref name="current"/>, then re-reads and verifies.</summary>
    public PowerState Apply(PowerState current, PowerChange desired)
    {
        using var operation = bios.EnterOperation();
        var fresh = Read();
        // Preserve fields the caller did not edit, even if another process changed them.
        desired = desired with
        {
            ChargeMode = desired.ChargeMode == current.ChargeMode ? fresh.ChargeMode : desired.ChargeMode,
            ChargeStart = desired.ChargeStart == current.ChargeStart ? fresh.ChargeStart : desired.ChargeStart,
            ChargeStop = desired.ChargeStop == current.ChargeStop ? fresh.ChargeStop : desired.ChargeStop
        };
        current = fresh;
        Validate(current, desired);

        var writesCharge = desired.ChargeMode != current.ChargeMode;
        var writesThresholds = desired.ChargeMode == CustomChargeMode && current.HasCustomThresholds &&
            (desired.ChargeStart != current.ChargeStart || desired.ChargeStop != current.ChargeStop);

        if ((writesCharge || writesThresholds) && current.AdminPasswordSet)
            throw new BiosException(AdminPasswordError);

        if (writesCharge)
            bios.SetAttribute(ChargeModeAttr, desired.ChargeMode!);

        // Thresholds are only writable in Custom mode. Order the two writes so that
        // start < stop holds after each one, whichever direction they move.
        if (writesThresholds)
        {
            var writes = new List<(string Attr, int Value)>();
            if (desired.ChargeStart != current.ChargeStart) writes.Add((ChargeStartAttr, desired.ChargeStart!.Value));
            if (desired.ChargeStop != current.ChargeStop) writes.Add((ChargeStopAttr, desired.ChargeStop!.Value));
            if (desired.ChargeStop > current.ChargeStop) writes.Reverse();
            foreach (var (attr, value) in writes)
                bios.SetAttribute(attr, value.ToString(CultureInfo.InvariantCulture));
        }

        var after = Read();
        var mismatch =
            after.ChargeMode != desired.ChargeMode ||
            (desired.ChargeMode == CustomChargeMode && current.HasCustomThresholds &&
             (after.ChargeStart != desired.ChargeStart || after.ChargeStop != desired.ChargeStop));
        if (mismatch)
            throw new BiosException(
                $"Verification failed. BIOS reports {after.ChargeMode}" +
                (after.HasCustomThresholds ? $" {after.ChargeStart}-{after.ChargeStop}%." : "."));

        return after;
    }

    static void Validate(PowerState current, PowerChange desired)
    {
        if (current.ChargeMode != desired.ChargeMode &&
            (!current.HasCharging || desired.ChargeMode is null || current.ChargeModes.All(o => o.Value != desired.ChargeMode)))
            throw new ArgumentException($"Unsupported charge mode '{desired.ChargeMode}'.");
        if (desired.ChargeMode != CustomChargeMode)
            return;

        var editingThresholds = desired.ChargeStart != current.ChargeStart || desired.ChargeStop != current.ChargeStop;
        if (!current.HasCustomThresholds)
        {
            if (editingThresholds)
                throw new ArgumentException("Custom charging thresholds are not supported on this BIOS.");
            return;
        }
        if (desired.ChargeStart is not { } start || desired.ChargeStop is not { } stop)
            throw new ArgumentException("Custom charging thresholds must specify start and stop percentages.");

        var (startMin, startMax) = current.ChargeStartRange;
        var (stopMin, stopMax) = current.ChargeStopRange;
        if (start < startMin || start > startMax)
            throw new ArgumentException($"Charge start must be {startMin}-{startMax}%.");
        if (stop < stopMin || stop > stopMax)
            throw new ArgumentException($"Charge stop must be {stopMin}-{stopMax}%.");
        if (stop - start < MinChargeGap)
            throw new ArgumentException($"Charge stop must be at least {MinChargeGap}% above start.");
    }

    // Show only what this BIOS offers; fall back to the raw value for anything unrecognised.
    static IReadOnlyList<SettingOption> OptionsFor(BiosAttribute attr, SettingOption[] known) =>
        (attr.IsReadOnly ? new[] { attr.CurrentValue } : attr.PossibleValues)
            .Select(v => known.FirstOrDefault(k => k.Value == v) ?? new SettingOption(v, v, ""))
            .ToList();
}
