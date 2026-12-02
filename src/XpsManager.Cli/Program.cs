using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using XpsManager.Core;

// Usage (elevated for BIOS/fan/sensor reads and writes):
//   xpsm [status] [--json]
//   xpsm charge <mode> [start stop] [--json]
//   xpsm thermal <Optimized|Cool|Quiet|UltraPerformance|ultra> [--json]
//   xpsm fan <auto|max|rpm|curve-name> [--json]
//   xpsm link <on|off> [--json]
// Fan and link changes are saved to the policy the XPS Manager service (or app) follows.

var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
};

var json = args.Any(a => a == "--json");
var positional = args.Where(a => a is not "--json").ToArray();

if (positional is ["-h"] or ["--help"] or ["help"])
{
    PrintUsage(Console.Out);
    return 0;
}

try
{
    if (positional is ["fan", _] or ["fan", "custom", _])
    {
        var fanArg = positional[^1];
        var store = new RegistryPolicyStore();
        var config = store.Read();
        FanSetting? setting = fanArg.ToLowerInvariant() switch
        {
            "auto" => FanSetting.Auto,
            "max" => FanSetting.ForRpm(FanController.MaxTargetRpm),
            _ when int.TryParse(fanArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rpm)
                && rpm is >= FanController.MinTargetRpm and <= FanController.MaxTargetRpm => FanSetting.ForRpm(rpm),
            _ => config.FindCurve(fanArg) is { } curve ? FanSetting.ForCurve(curve.Name) : null
        };
        if (setting is null)
        {
            var message = $"Fan argument must be 'auto', 'max', a target RPM ({FanController.MinTargetRpm}-{FanController.MaxTargetRpm}) or a curve: {string.Join(", ", config.Curves.Select(c => c.Name))}.";
            if (json) Console.Error.WriteLine(JsonSerializer.Serialize(new { error = message }, jsonOptions));
            else Console.Error.WriteLine("error: " + message);
            return 2;
        }
        if (!FanSupport.CanWrite(SystemInfo.CurrentDevice, config.AllowUnverifiedFanControl))
            throw new InvalidOperationException(FanSupport.UnverifiedNote);

        var (updated, scope) = PolicyEdits.WithFan(config, setting, new WindowsPowerModeClient().Read());
        store.Write(updated);
        var notified = ServiceNotifier.ConfigurationChanged();
        if (!notified && setting.Kind == FanSettingKind.Curve)
            Console.Error.WriteLine("warning: saved, but curves run only while the XPS Manager service or app is running.");
        if (!notified && setting.Kind != FanSettingKind.Curve)
        {
            // No host is running: apply once directly, as earlier versions did.
            var fans = new FanController(new DellFanClient());
            PrintFanOnly(setting.Kind == FanSettingKind.Auto ? fans.SetAuto() : fans.SetCustomRpm(setting.Rpm!.Value), 0);
            return 0;
        }
        var label = scope is { } m ? $"{setting.Label} in {WindowsPowerModeClient.Label(m)}" : setting.Label;
        if (json) Console.WriteLine(JsonSerializer.Serialize(new { fan = label, service = notified }, jsonOptions));
        else Console.WriteLine($"fans:    {label}{(notified ? " (applied by the service)" : "")}");
        return 0;
    }

    if (positional is ["link", var linkArg] && linkArg is "on" or "off")
    {
        var store = new RegistryPolicyStore();
        store.Write(store.Read() with { LinkWindowsPowerMode = linkArg == "on" });
        var notified = ServiceNotifier.ConfigurationChanged();
        if (json) Console.WriteLine(JsonSerializer.Serialize(new { linkWindowsPowerMode = linkArg == "on", service = notified }, jsonOptions));
        else Console.WriteLine($"link:    {(linkArg == "on" ? "following Windows power mode" : "off")}{(notified ? "" : " (takes effect when the service or app runs)")}");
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
        var winMode = new WindowsPowerModeClient().Read();
        if (new RegistryPolicyStore().Read().LinkWindowsPowerMode)
            Console.Error.WriteLine("note: XPS Manager follows the Windows power mode; the next mode change applies its mapped profile.");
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
    output.WriteLine("usage: xpsm [status | charge <mode> [start stop] | thermal <mode> | fan <auto|max|rpm|curve> | link <on|off>] [--json]");
}

static class ServiceNotifier
{
    /// <summary>Asks the XPS Manager service to re-read its configuration; false when it isn't running.</summary>
    public static bool ConfigurationChanged()
    {
        try
        {
            using var service = new System.ServiceProcess.ServiceController("XpsManagerService");
            if (service.Status != System.ServiceProcess.ServiceControllerStatus.Running) return false;
            service.ExecuteCommand(128);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }
}
