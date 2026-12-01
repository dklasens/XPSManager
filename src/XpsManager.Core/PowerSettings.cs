using System.Globalization;

namespace XpsManager.Core;

/// <param name="ShortLabel">Compact label for tight controls; defaults to <paramref name="Label"/>.</param>
public sealed record SettingOption(string Value, string Label, string Description, string? ShortLabel = null)
{
    public string ShortLabel { get; } = ShortLabel ?? Label;
}

/// <summary>The power-related BIOS settings the app manages, as currently set.</summary>
public sealed record PowerState(
    string? ThermalMode,
    string? ChargeMode,
    int? ChargeStart,
    int? ChargeStop,
    IReadOnlyList<SettingOption> ThermalModes,
    IReadOnlyList<SettingOption> ChargeModes,
    (int Min, int Max) ChargeStartRange,
    (int Min, int Max) ChargeStopRange,
    bool AdminPasswordSet = false)
{
    public bool HasThermal => ThermalMode is not null && ThermalModes.Count > 0;
    public bool HasCharging => ChargeMode is not null && ChargeModes.Count > 0;
    public bool HasCustomThresholds => ChargeStart is not null && ChargeStop is not null;
    public PowerChange ToChange() => new(ThermalMode, ChargeMode, ChargeStart, ChargeStop);
}

public sealed record PowerChange(string? ThermalMode, string? ChargeMode, int? ChargeStart, int? ChargeStop);

public sealed class PowerSettings(IBiosClient bios)
{
    public const string ThermalAttr = "ThermalManagement";
    public const string ChargeModeAttr = "PrimaryBattChargeCfg";
    public const string ChargeStartAttr = "CustomChargeStart";
    public const string ChargeStopAttr = "CustomChargeStop";
    public const string CustomChargeMode = "Custom";
    public const string ExpressChargeMode = "Express";
    public const string PrimarilyAcChargeMode = "PrimAcUse";
    public const string AdminPasswordError = "A BIOS administrator password is set. Clear it in BIOS setup before changing settings in XPS Manager.";

    /// <summary>Dell requires the stop threshold to be at least this far above the start.</summary>
    public const int MinChargeGap = 5;

    public IDisposable EnterOperation() => bios.EnterOperation();

    public bool IsAdminPasswordSet() => bios.IsAdminPasswordSet();

    public BiosAttribute ReadChargeMode()
    {
        using var operation = EnterOperation();
        return Require(bios.ReadAttributes([ChargeModeAttr]), ChargeModeAttr);
    }

    /// <summary>Changes only charging policy, preserving thermal mode and custom thresholds.</summary>
    public void SetChargeMode(string value)
    {
        using var operation = EnterOperation();
        var current = ReadChargeMode();
        if (current.CurrentValue == value) return;
        if (bios.IsAdminPasswordSet())
            throw new BiosException(AdminPasswordError);
        if (current.IsReadOnly || !current.PossibleValues.Contains(value, StringComparer.Ordinal))
            throw new BiosException($"Charge mode '{value}' is not writable on this BIOS.");
        bios.SetAttribute(ChargeModeAttr, value);
        if (ReadChargeMode().CurrentValue != value)
            throw new BiosException("Charge mode did not verify after writing.");
    }

    public BiosAttribute ReadThermal()
    {
        using var operation = EnterOperation();
        return Require(bios.ReadAttributes([ThermalAttr]), ThermalAttr);
    }

    /// <summary>Service boundary: can write only the thermal attribute, after fresh validation.</summary>
    public void SetThermal(string value)
    {
        using var operation = EnterOperation();
        var current = ReadThermal();
        if (current.IsReadOnly || !current.PossibleValues.Contains(value, StringComparer.Ordinal))
            throw new BiosException($"Thermal mode '{value}' is not writable on this BIOS.");
        if (current.CurrentValue == value) return;
        if (bios.IsAdminPasswordSet())
            throw new BiosException(AdminPasswordError);
        bios.SetAttribute(ThermalAttr, value);
        if (ReadThermal().CurrentValue != value) throw new BiosException("Thermal mode did not verify after writing.");
    }

    static readonly SettingOption[] KnownThermalModes =
    [
        new("Optimized", "Optimized", "Balanced performance, fan noise and temperature. BIOS default."),
        new("Cool", "Cool", "Keeps the chassis cooler; performance and fans are reduced to match."),
        new("Quiet", "Quiet", "Keeps fan noise down at the cost of performance."),
        new("Performance", "Ultra Performance", "Maximum sustained performance; more heat and fan noise.", "Ultra"),
        new("UltraPerformance", "Ultra Performance", "Maximum sustained performance; more heat and fan noise.", "Ultra"),
    ];

    static readonly SettingOption[] KnownChargeModes =
    [
        new("Adaptive", "Adaptive", "BIOS learns your usage and adjusts charging to suit."),
        new("Standard", "Standard", "Charges fully at a standard rate."),
        new("Express", "ExpressCharge", "Charges faster; more wear on the battery over time.", "Express"),
        new("PrimAcUse", "Primarily AC use", "Holds a lower charge to extend life when mostly plugged in.", "Mostly AC"),
        new(CustomChargeMode, "Custom", "You choose when charging starts and stops."),
    ];

    public static string ChargeModeLabel(string value) =>
        KnownChargeModes.FirstOrDefault(k => k.Value == value)?.Label ?? value;

    public static string ThermalModeLabel(string value) =>
        KnownThermalModes.FirstOrDefault(k => k.Value == value)?.Label ?? value;

    public PowerState Read()
    {
        using var operation = EnterOperation();
        var attrs = bios.ReadAttributes([ThermalAttr, ChargeModeAttr, ChargeStartAttr, ChargeStopAttr]);
        attrs.TryGetValue(ThermalAttr, out var thermal);
        attrs.TryGetValue(ChargeModeAttr, out var charge);
        if (thermal is null && charge is null)
            throw new BiosException("No supported Dell thermal or battery charging BIOS attributes were found on this machine.");

        attrs.TryGetValue(ChargeStartAttr, out var start);
        attrs.TryGetValue(ChargeStopAttr, out var stop);

        int? startValue = null, stopValue = null;
        var startRange = (0, 100);
        var stopRange = (0, 100);
        if (charge is not null && start is not null && stop is not null &&
            int.TryParse(start.CurrentValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStart) &&
            int.TryParse(stop.CurrentValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStop))
        {
            startValue = parsedStart;
            stopValue = parsedStop;
            startRange = start.IsReadOnly ? (parsedStart, parsedStart) : (start.Min ?? 0, start.Max ?? 100);
            stopRange = stop.IsReadOnly ? (parsedStop, parsedStop) : (stop.Min ?? 0, stop.Max ?? 100);
        }

        var chargeModes = charge is null ? (IReadOnlyList<SettingOption>)[] : OptionsFor(charge, KnownChargeModes);
        // Hide Custom mode when threshold attributes are missing, unless the BIOS is currently in Custom mode.
        if (charge is not null && (startValue is null || stopValue is null) && charge.CurrentValue != CustomChargeMode)
            chargeModes = chargeModes.Where(o => o.Value != CustomChargeMode).ToList();

        return new PowerState(
            ThermalMode: thermal?.CurrentValue,
            ChargeMode: charge?.CurrentValue,
            ChargeStart: startValue,
            ChargeStop: stopValue,
            ThermalModes: thermal is null ? [] : OptionsFor(thermal, KnownThermalModes),
            ChargeModes: chargeModes,
            ChargeStartRange: startRange,
            ChargeStopRange: stopRange,
            AdminPasswordSet: bios.IsAdminPasswordSet());
    }

    /// <summary>Writes only what differs from <paramref name="current"/>, then re-reads and verifies.</summary>
    public PowerState Apply(PowerState current, PowerChange desired)
    {
        using var operation = EnterOperation();
        var fresh = Read();
        // Preserve fields the caller did not edit, even if another process changed them.
        desired = desired with
        {
            ThermalMode = desired.ThermalMode == current.ThermalMode ? fresh.ThermalMode : desired.ThermalMode,
            ChargeMode = desired.ChargeMode == current.ChargeMode ? fresh.ChargeMode : desired.ChargeMode,
            ChargeStart = desired.ChargeStart == current.ChargeStart ? fresh.ChargeStart : desired.ChargeStart,
            ChargeStop = desired.ChargeStop == current.ChargeStop ? fresh.ChargeStop : desired.ChargeStop
        };
        current = fresh;
        Validate(current, desired);

        var writesThermal = desired.ThermalMode != current.ThermalMode;
        var writesCharge = desired.ChargeMode != current.ChargeMode;
        var writesThresholds = desired.ChargeMode == CustomChargeMode && current.HasCustomThresholds &&
            (desired.ChargeStart != current.ChargeStart || desired.ChargeStop != current.ChargeStop);

        if ((writesThermal || writesCharge || writesThresholds) && current.AdminPasswordSet)
            throw new BiosException(AdminPasswordError);

        if (writesThermal)
            bios.SetAttribute(ThermalAttr, desired.ThermalMode!);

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
            after.ThermalMode != desired.ThermalMode ||
            after.ChargeMode != desired.ChargeMode ||
            (desired.ChargeMode == CustomChargeMode && current.HasCustomThresholds &&
             (after.ChargeStart != desired.ChargeStart || after.ChargeStop != desired.ChargeStop));
        if (mismatch)
            throw new BiosException(
                $"BIOS accepted the change but reads back differently: " +
                $"thermal={after.ThermalMode ?? "unavailable"}, charge={after.ChargeMode ?? "unavailable"}" +
                (after.HasCustomThresholds ? $" {after.ChargeStart}-{after.ChargeStop}%." : "."));

        return after;
    }

    static void Validate(PowerState current, PowerChange desired)
    {
        if (current.ThermalMode != desired.ThermalMode &&
            (!current.HasThermal || desired.ThermalMode is null || current.ThermalModes.All(o => o.Value != desired.ThermalMode)))
            throw new ArgumentException($"Unsupported thermal mode '{desired.ThermalMode}'.");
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

    static BiosAttribute Require(IReadOnlyDictionary<string, BiosAttribute> attrs, string name) =>
        attrs.TryGetValue(name, out var a) ? a : throw new BiosException($"BIOS attribute '{name}' not found.");

    // Show only what this BIOS offers; fall back to the raw value for anything unrecognised.
    static IReadOnlyList<SettingOption> OptionsFor(BiosAttribute attr, SettingOption[] known) =>
        (attr.IsReadOnly ? new[] { attr.CurrentValue } : attr.PossibleValues)
            .Select(v => known.FirstOrDefault(k => k.Value == v) ?? new SettingOption(v, v, ""))
            .ToList();
}
