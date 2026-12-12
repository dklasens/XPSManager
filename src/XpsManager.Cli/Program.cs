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
// Fan and link changes are saved to the policy the XPS Manager service (or app) follows. A curve or fixed speed only
// runs under a host that watches the temperature; with none running it is saved and exit code 3 says it is not applied.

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

        var windowsMode = new WindowsPowerModeClient().Read();
        var updated = store.Update(c => PolicyEdits.WithFan(c, setting, windowsMode).Config);
        var scope = PolicyEdits.WithFan(updated, setting, windowsMode).Scope;
        var edit = new FanEdit(updated, scope);
        var label = edit.Label;
        var asked = DateTimeOffset.Now;
        var host = HostNotifier.ConfigurationChanged();
        var (status, superseded) = await PolicyConfirmation.WaitAsync(store, updated, asked, TimeSpan.FromSeconds(6));

        // Hold ownership across the final edit check and the entire one-shot BIOS handback.
        using var owner = !superseded && status is null && setting.Kind == FanSettingKind.Auto
            ? FanOwnership.TryAcquire(TimeSpan.Zero) : null;
        if (superseded || store.Read().EditId != updated.EditId)
        {
            if (json) Console.WriteLine(JsonSerializer.Serialize(new { fan = label, saved = true, applied = false, reason = "superseded" }, jsonOptions));
            else Console.Error.WriteLine($"A newer edit superseded {label}.");
            return 3;
        }
        if (owner is not null)
        {
            // No host: returning the fans to the BIOS is safe to do once, directly.
            var fans = new FanController(new DellFanClient());
            PrintFanOnly(fans.SetAuto(), 0);
            return 0;
        }
        if (status is null)
        {
            // A curve or fixed speed needs a host that watches the temperature; nothing is written to the fans here.
            var why = host == "service" ? "the XPS Manager service has not confirmed it yet"
                : "no XPS Manager service or app is running to apply it";
            if (json) Console.WriteLine(JsonSerializer.Serialize(new { fan = label, saved = true, applied = false, reason = why }, jsonOptions));
            else Console.Error.WriteLine($"saved, not applied: {label} ({why}). It applies when the service or app runs.");
            return 3;
        }
        var result = edit.Result(status);
        if (result is FanApplyResult.Unavailable or FanApplyResult.Failed)
        {
            var hostError = status.FanError ?? (result == FanApplyResult.Unavailable ? "Fan control unavailable" : "Fan control failed");
            if (json) Console.WriteLine(JsonSerializer.Serialize(new { fan = label, saved = true, applied = false, host = status.Host, error = hostError }, jsonOptions));
            else Console.Error.WriteLine($"saved, but the {status.Host} reported: {hostError}");
            return 1;
        }
        if (result != FanApplyResult.Applied)
        {
            var reason = result switch
            {
                FanApplyResult.DeferredToBios => "BIOS in control",
                FanApplyResult.InactiveMode => "Windows power mode changed",
                FanApplyResult.CriticalOverride => "full speed for safety",
                _ => "awaiting confirmation"
            };
            if (json) Console.WriteLine(JsonSerializer.Serialize(new { fan = label, saved = true, applied = false, host = status.Host, control = FanControlName(status.FanState), reason }, jsonOptions));
            else Console.WriteLine($"fans:    {label} saved ({reason})");
            return result == FanApplyResult.Pending ? 3 : 0;
        }
        if (json) Console.WriteLine(JsonSerializer.Serialize(new { fan = label, saved = true, applied = true, host = status.Host, control = FanControlName(status.FanState) }, jsonOptions));
        else Console.WriteLine($"fans:    {label} (applied by the {status.Host})");
        return 0;
    }

    if (positional is ["link", var linkArg] && linkArg is "on" or "off")
    {
        var store = new RegistryPolicyStore();
        var savedLink = store.Update(c => c with { LinkWindowsPowerMode = linkArg == "on" });
        var linkAsked = DateTimeOffset.Now;
        HostNotifier.ConfigurationChanged();
        var (linkStatus, superseded) = await PolicyConfirmation.WaitAsync(store, savedLink, linkAsked, TimeSpan.FromSeconds(6));
        if (superseded || store.Read().EditId != savedLink.EditId)
        {
            if (json) Console.WriteLine(JsonSerializer.Serialize(new { linkWindowsPowerMode = linkArg == "on", service = false, reason = "superseded" }, jsonOptions));
            else Console.Error.WriteLine("A newer edit superseded the link setting.");
            return 3;
        }
        if (linkStatus?.LastError is { } linkError)
        {
            if (json) Console.WriteLine(JsonSerializer.Serialize(new { linkWindowsPowerMode = linkArg == "on", service = true, error = linkError }, jsonOptions));
            else Console.Error.WriteLine($"Link saved, host reported {linkError}");
            return 1;
        }
        var notified = linkStatus is not null;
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
    var fanControl = ReadFanControl();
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

    PrintState(state, fanSnapshot, fanControl, thermalSensors, windowsPowerMode, readMs, applyMs);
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

/// <summary>
/// Who controls the fans, from the host that owns them. Fan speeds read from the EC cannot show this, so without a
/// confirmed owner the answer is "unknown" rather than an assumed auto.
/// </summary>
static (string Control, int? TargetRpm) ReadFanControl()
{
    try
    {
        var owner = FanOwnership.Probe();
        if (owner == FanOwnerState.Free) return ("bios", null);
        if (owner == FanOwnerState.Held && new RegistryPolicyStore().ReadStatus() is { } st)
        {
            if (st.OwnsFans) return (FanControlName(st.FanState), st.TargetRpm);
            if (st.FanState == FanControlState.Bios) return ("bios", null);
        }
        return ("unknown", null);
    }
    catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { return ("unknown", null); }
}

static string FanControlName(FanControlState state) => state switch
{
    FanControlState.Bios or FanControlState.SafetyBios => "bios",
    FanControlState.Curve => "curve",
    FanControlState.Fixed => "fixed",
    FanControlState.Critical => "full-speed",
    _ => "handback-pending",
};

static object? FormatFansJson(FanSnapshot f, (string Control, int? TargetRpm) control) => f.IsSupported
    ? new
    {
        control = control.Control,
        targetRpm = control.TargetRpm,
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
        Console.WriteLine(JsonSerializer.Serialize(new { applyMs, fan = FormatFansJson(f, ("bios", null)) }, jsonOptions));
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

void PrintState(PowerState s, FanSnapshot f, (string Control, int? TargetRpm) fanControl, ThermalSnapshot temps, WindowsPowerMode? winMode, long readMs, long? applyMs)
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
            fan = FormatFansJson(f, fanControl),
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
    Console.WriteLine(FormatFansLine(f) + $"   control: {fanControl.Control}{(fanControl.TargetRpm is { } t ? $" {t} RPM" : "")}");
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

static class HostNotifier
{
    /// <summary>
    /// Tells the active host to re-read its configuration: the service through its control code, otherwise an app that
    /// hosts the engine itself through a machine-wide event. Returns "service" or "app" for the host that was asked.
    /// </summary>
    public static string ConfigurationChanged()
    {
        try
        {
            using var service = new System.ServiceProcess.ServiceController("XpsManagerService");
            if (service.Status == System.ServiceProcess.ServiceControllerStatus.Running)
            {
                service.ExecuteCommand(128);
                return "service";
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        FanOwnership.SignalConfigChanged();
        return "app";
    }

}
