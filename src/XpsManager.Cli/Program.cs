using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using XpsManager.Core;

// Usage (elevated for BIOS/fan/sensor reads and writes):
//   xpsm [status] [--json]
//   xpsm charge <mode> [start stop] [--json]
//   xpsm thermal <Optimized|Cool|Quiet|UltraPerformance|ultra> [--link] [--json]
//   xpsm fan <auto|max|rpm> [--json]
//   xpsm fan custom <rpm> [--json]

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
};

var json = args.Any(a => a == "--json");
var linkWinPower = args.Any(a => a == "--link");
var positional = args.Where(a => a is not ("--json" or "--link")).ToArray();

if (positional is ["-h"] or ["--help"] or ["help"])
{
    PrintUsage(Console.Out);
    return 0;
}

try
{
    if (positional is ["fan", _] or ["fan", "custom", _])
    {
        if (!TryParseFanCommand(positional, out var targetRpm))
        {
            if (json) Console.Error.WriteLine(JsonSerializer.Serialize(new { error = $"Fan argument must be 'auto', 'max', or a target RPM ({FanController.MinTargetRpm}-{FanController.MaxTargetRpm})." }, jsonOptions));
            else PrintUsage(Console.Error);
            return 2;
        }

        var fanSw = Stopwatch.StartNew();
        var fans = new FanController(new DellFanClient());
        var fanState = targetRpm is { } rpm ? fans.SetCustomRpm(rpm) : fans.SetAuto();
        PrintFanOnly(fanState, fanSw.ElapsedMilliseconds);
        return 0;
    }

    if (positional is ["thermal", var thermalArg])
    {
        var normalized = string.Equals(thermalArg, "ultra", StringComparison.OrdinalIgnoreCase)
            ? "UltraPerformance"
            : thermalArg;
        var swThermal = Stopwatch.StartNew();
        var powerSettings = new PowerSettings(new BiosClient());
        var updated = powerSettings.SetThermalMode(normalized);
        var winPowerClient = new WindowsPowerModeClient();
        if (linkWinPower && WindowsPowerModeClient.ForThermalMode(updated.ThermalMode) is { } desiredWin)
            winPowerClient.Set(desiredWin);
        var winMode = winPowerClient.Read();
        PrintThermalOnly(updated, winMode, swThermal.ElapsedMilliseconds);
        return 0;
    }

    if (positional is not ([] or ["status"] or ["charge", _] or ["charge", PowerSettings.CustomChargeMode, _, _]))
    {
        if (json) Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "Invalid arguments. Run 'xpsm --help' for usage." }, jsonOptions));
        else PrintUsage(Console.Error);
        return 2;
    }

    var sw = Stopwatch.StartNew();
    var power = new PowerSettings(new BiosClient());
    var state = power.Read();
    var fanSnapshot = ReadFansSafely();
    var thermalSensors = ThermalSensors.Read();
    var windowsPowerMode = new WindowsPowerModeClient().Read();
    var readMs = sw.ElapsedMilliseconds;
    long? applyMs = null;

    switch (positional)
    {
        case [] or ["status"]:
            break;
        case ["charge", var mode]:
            (state, applyMs) = Apply(power, state, state.ToChange() with { ChargeMode = mode });
            break;
        case ["charge", var mode, var startText, var stopText]:
            if (!int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ||
                !int.TryParse(stopText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var stop))
                throw new ArgumentException("Custom charge start and stop thresholds must be integers.");
            (state, applyMs) = Apply(power, state, state.ToChange() with { ChargeMode = mode, ChargeStart = start, ChargeStop = stop });
            break;
    }

    PrintState(state, fanSnapshot, thermalSensors, windowsPowerMode, readMs, applyMs);
    return 0;
}
catch (Exception e) when (e is BiosException or ArgumentException or InvalidOperationException or InvalidDataException
    or UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException
    or System.ComponentModel.Win32Exception or JsonException)
{
    if (json) Console.Error.WriteLine(JsonSerializer.Serialize(new { error = e.Message }, jsonOptions));
    else Console.Error.WriteLine($"error: {e.Message}");
    return 1;
}

static bool TryParseFanCommand(string[] positional, out int? targetRpm)
{
    targetRpm = null;
    if (positional is ["fan", var arg])
    {
        if (string.Equals(arg, "auto", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(arg, "max", StringComparison.OrdinalIgnoreCase))
        {
            targetRpm = FanController.MaxTargetRpm;
            return true;
        }
        if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rpm))
        {
            targetRpm = rpm;
            return true;
        }
        return false;
    }

    if (positional is ["fan", "custom", var customArg] &&
        int.TryParse(customArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var customRpm))
    {
        targetRpm = customRpm;
        return true;
    }

    return false;
}

static FanSnapshot ReadFansSafely()
{
    try { return new FanController(new DellFanClient()).Read(); }
    catch (Exception e) when (e is BiosException or UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
    { return new FanSnapshot(false, FanMode.Auto, [], Note: e.Message); }
}

static (PowerState State, long ElapsedMs) Apply(PowerSettings power, PowerState state, PowerChange change)
{
    var sw = Stopwatch.StartNew();
    var result = power.Apply(state, change);
    return (result, sw.ElapsedMilliseconds);
}

static object? FormatFansJson(FanSnapshot f) => f.IsSupported
    ? new
    {
        mode = f.Mode.ToString().ToLowerInvariant(),
        targetRpm = f.TargetRpm,
        minTargetRpm = FanController.MinTargetRpm,
        maxTargetRpm = FanController.MaxTargetRpm,
        channels = f.Fans.Select(c => new { index = c.Index, rpm = c.Rpm, maxNominalRpm = c.MaxNominalRpm }).ToArray()
    }
    : null;

static object? FormatThermalJson(PowerState s) => s.HasThermal
    ? new
    {
        current = s.ThermalMode,
        available = s.AvailableThermalModes.Select(o => o.Value).ToArray()
    }
    : null;

static object? FormatTemperaturesJson(ThermalSnapshot t) => t.IsSupported
    ? new
    {
        source = t.Source,
        sensors = t.Sensors.Select(s => new { label = s.Label, celsius = s.Celsius, type = $"0x{s.RawType:X2}" }).ToArray()
    }
    : null;

void PrintFanOnly(FanSnapshot f, long applyMs)
{
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { applyMs, fan = FormatFansJson(f) }, jsonOptions));
        return;
    }

    var label = f.TargetRpm is { } target ? $"custom {target} RPM" : f.Mode.ToString().ToLowerInvariant();
    Console.WriteLine($"# fan {label} applied in {applyMs} ms");
    Console.WriteLine(FormatFansLine(f));
}

void PrintThermalOnly(PowerState s, WindowsPowerMode? winMode, long applyMs)
{
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            applyMs,
            thermal = FormatThermalJson(s),
            windowsPowerMode = winMode is { } w ? WindowsPowerModeClient.Label(w) : null
        }, jsonOptions));
        return;
    }

    Console.WriteLine($"# thermal {s.ThermalMode} applied + verified in {applyMs} ms");
    Console.WriteLine(FormatThermalLine(s));
    if (winMode is { } m)
        Console.WriteLine($"winpwr:  {WindowsPowerModeClient.Label(m)}");
}

void PrintState(PowerState s, FanSnapshot f, ThermalSnapshot temps, WindowsPowerMode? winMode, long readMs, long? applyMs)
{
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            readMs,
            applyMs,
            adminPasswordSet = s.AdminPasswordSet,
            charge = s.HasCharging ? new
            {
                current = s.ChargeMode,
                available = s.ChargeModes.Select(o => o.Value).ToArray(),
                custom = s.HasCustomThresholds ? new
                {
                    start = s.ChargeStart,
                    stop = s.ChargeStop,
                    startMin = s.ChargeStartRange.Min,
                    startMax = s.ChargeStartRange.Max,
                    stopMin = s.ChargeStopRange.Min,
                    stopMax = s.ChargeStopRange.Max
                } : null
            } : null,
            thermal = FormatThermalJson(s),
            windowsPowerMode = winMode is { } w ? WindowsPowerModeClient.Label(w) : null,
            fan = FormatFansJson(f),
            temperatures = FormatTemperaturesJson(temps)
        }, jsonOptions));
        return;
    }

    Console.WriteLine($"# read in {readMs} ms");
    if (applyMs is { } ms) Console.WriteLine($"# applied + verified in {ms} ms");
    if (s.AdminPasswordSet)
        Console.WriteLine("warning: BIOS administrator password is set (settings are read-only)");
    Console.WriteLine(s.HasCharging
        ? $"charge:  {s.ChargeMode}   [{string.Join('|', s.ChargeModes.Select(o => o.Value))}]"
        : "charge:  unavailable");
    Console.WriteLine(s.HasCustomThresholds
        ? $"custom:  {s.ChargeStart}-{s.ChargeStop}%   (start {s.ChargeStartRange.Min}-{s.ChargeStartRange.Max}, stop {s.ChargeStopRange.Min}-{s.ChargeStopRange.Max})"
        : "custom:  unavailable");
    Console.WriteLine(FormatThermalLine(s));
    if (winMode is { } wm)
        Console.WriteLine($"winpwr:  {WindowsPowerModeClient.Label(wm)}");
    Console.WriteLine(FormatFansLine(f));
    Console.WriteLine(FormatTemperaturesLine(temps));
}

static string FormatThermalLine(PowerState s) => s.HasThermal
    ? $"thermal: {s.ThermalMode}   [{string.Join('|', s.AvailableThermalModes.Select(o => o.Value))}]"
    : "thermal: unavailable";

static string FormatFansLine(FanSnapshot f)
{
    if (!f.IsSupported) return "fans:    unavailable";
    var rpms = string.Join(" / ", f.Fans.Select(c => c.Rpm is { } r ? $"{r} RPM" : "—"));
    var target = f.TargetRpm is { } t ? $"   (target {t} RPM)" : "";
    return $"fans:    {rpms}{target}   [auto|{FanController.MinTargetRpm}-{FanController.MaxTargetRpm}|max]";
}

static string FormatTemperaturesLine(ThermalSnapshot t) => t.IsSupported
    ? $"temps:   {string.Join(", ", t.Sensors.Select(s => $"{s.Label} {s.Celsius}C"))}   ({t.Source})"
    : "temps:   unavailable";

static void PrintUsage(TextWriter output)
{
    output.WriteLine("usage: xpsm [status | charge <mode> [start stop] | thermal <mode> [--link] | fan <auto|max|rpm>] [--json]");
}
