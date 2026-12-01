using System.Diagnostics;
using System.Globalization;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Serialization;
using XpsManager.Core;

// Usage (elevated for BIOS reads/writes):
//   xpsm [status] [--json]
//   xpsm thermal <mode> [--json]
//   xpsm charge <mode> [start stop] [--json]
//   xpsm auto status|on|off [--json]
//   xpsm boost status|start|return [--json]

const string ServiceName = "XpsManagerService";
var jsonOptions = new JsonSerializerOptions
{
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
};

var json = args.Any(a => a == "--json");
var positional = args.Where(a => a != "--json").ToArray();

if (positional is ["-h"] or ["--help"] or ["help"])
{
    PrintUsage(Console.Out);
    return 0;
}

try
{
    var boostStore = new ChargeBoostStore();

    if (positional is ["auto", var autoAction])
        return RunAuto(autoAction);

    if (positional is ["boost", var boostAction])
        return RunBoost(boostAction, boostStore);

    if (positional is not ([] or ["status"] or ["thermal", _] or ["charge", _] or ["charge", _, _, _]))
    {
        if (json) Console.Error.WriteLine(JsonSerializer.Serialize(new { error = "Invalid arguments. Run 'xpsm --help' for usage." }, jsonOptions));
        else PrintUsage(Console.Error);
        return 2;
    }

    var sw = Stopwatch.StartNew();
    var power = new PowerSettings(new BiosClient());
    var state = power.Read();
    var readMs = sw.ElapsedMilliseconds;
    long? applyMs = null;

    switch (positional)
    {
        case [] or ["status"]:
            break;
        case ["thermal", var mode]:
            (state, applyMs) = Apply(power, state, state.ToChange() with { ThermalMode = mode }, checkBoost: false, boostStore);
            break;
        case ["charge", var mode]:
            (state, applyMs) = Apply(power, state, state.ToChange() with { ChargeMode = mode }, checkBoost: true, boostStore);
            break;
        case ["charge", var mode, var startText, var stopText]:
            if (!int.TryParse(startText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ||
                !int.TryParse(stopText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var stop))
                throw new ArgumentException("Custom charge start and stop thresholds must be integers.");
            (state, applyMs) = Apply(power, state, state.ToChange() with { ChargeMode = mode, ChargeStart = start, ChargeStop = stop }, checkBoost: true, boostStore);
            break;
    }

    var boost = boostStore.Read();
    PrintState(state, boost, readMs, applyMs);
    return 0;
}
catch (Exception e) when (e is BiosException or ArgumentException or InvalidOperationException or InvalidDataException
    or UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException
    or System.ComponentModel.Win32Exception or System.ServiceProcess.TimeoutException or JsonException)
{
    if (json) Console.Error.WriteLine(JsonSerializer.Serialize(new { error = e.Message }, jsonOptions));
    else Console.Error.WriteLine($"error: {e.Message}");
    return 1;
}

int RunAuto(string action)
{
    using var service = new ServiceController(ServiceName);
    if (action is "on" or "off")
    {
        var status = service.Status; // Fail before saving when the service isn't installed.
        AutoSwitchStore.Write(AutoSwitchStore.Read() with { Enabled = action == "on" });
        if (status != ServiceControllerStatus.Running && action == "on")
        {
            service.Start();
            service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
        }
        service.Refresh();
        if (service.Status == ServiceControllerStatus.Running) service.ExecuteCommand(128);
    }
    else if (action != "status")
    {
        throw new ArgumentException("usage: xpsm auto status|on|off [--json]");
    }

    var config = AutoSwitchStore.Read();
    var serviceStatus = TryGetServiceStatus(service);
    var last = AutoSwitchStore.Status();
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            enabled = config.Enabled,
            service = serviceStatus ?? "not installed",
            mapping = config.Mapping.ToDictionary(p => p.Key.ToString(), p => p.Value),
            lastAppliedMode = last.Mode,
            lastAppliedAt = last.AppliedAt,
            lastTrigger = last.Trigger,
            lastError = last.Error
        }, jsonOptions));
    }
    else
    {
        Console.WriteLine($"automatic: {(config.Enabled ? "on" : "off")}");
        Console.WriteLine($"service:   {serviceStatus ?? "not installed"}");
        foreach (var row in config.Mapping) Console.WriteLine($"{row.Key}: {row.Value}");
        Console.WriteLine(last);
    }
    return 0;
}

int RunBoost(string action, ChargeBoostStore boostStore)
{
    if (action is not ("status" or "start" or "return"))
        throw new ArgumentException("usage: xpsm boost status|start|return [--json]");

    string? restored = null;
    if (action == "start")
    {
        EnsureChargeBoostServiceRunning();
        var power = new PowerSettings(new BiosClient());
        new ChargeBoost(power, boostStore).Start();
    }
    else if (action == "return")
    {
        var power = new PowerSettings(new BiosClient());
        restored = new ChargeBoost(power, boostStore).ReturnNow();
    }

    var state = boostStore.Read();
    using var service = new ServiceController(ServiceName);
    var serviceStatus = TryGetServiceStatus(service);

    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            active = state is not null,
            expiresAt = state?.ExpiresAt,
            returnMode = state?.EffectiveReturnMode,
            error = string.IsNullOrEmpty(state?.Error) ? null : state.Error,
            restoredMode = restored,
            service = serviceStatus ?? "not installed"
        }, jsonOptions));
    }
    else if (state is not null)
    {
        Console.WriteLine($"boost:   active (returns to {PowerSettings.ChargeModeLabel(state.EffectiveReturnMode)} at {state.ExpiresAt.LocalDateTime:yyyy-MM-dd HH:mm})");
        Console.WriteLine($"service: {serviceStatus ?? "not installed"}");
        if (!string.IsNullOrEmpty(state.Error)) Console.WriteLine($"error:   {state.Error}");
    }
    else
    {
        Console.WriteLine(restored is not null
            ? $"boost:   inactive (restored {PowerSettings.ChargeModeLabel(restored)})"
            : "boost:   inactive");
        Console.WriteLine($"service: {serviceStatus ?? "not installed"}");
    }
    return 0;
}

static void EnsureChargeBoostServiceRunning()
{
    var installedExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "XPS Manager", "XpsManager.exe");
    if (!File.Exists(installedExe) ||
        !Version.TryParse(FileVersionInfo.GetVersionInfo(installedExe).FileVersion, out var version) ||
        version < new Version(2, 1, 0))
        throw new InvalidOperationException("Install XPS Manager 2.1 or newer before starting the charging timer.");

    using var service = new ServiceController(ServiceName);
    ServiceControllerStatus status;
    try { status = service.Status; }
    catch (InvalidOperationException e) when (e.InnerException is System.ComponentModel.Win32Exception { NativeErrorCode: 1060 })
    {
        throw new InvalidOperationException("The XPS Manager background service is not installed. Install XPS Manager before starting the charging timer.");
    }
    if (status == ServiceControllerStatus.StopPending)
        service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
    if (service.Status == ServiceControllerStatus.Stopped)
        service.Start();
    service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    service.ExecuteCommand(129);
}

static string? TryGetServiceStatus(ServiceController service)
{
    try { return service.Status.ToString(); }
    catch (InvalidOperationException) { return null; }
}

static (PowerState State, long ElapsedMs) Apply(PowerSettings power, PowerState state, PowerChange change, bool checkBoost, ChargeBoostStore boostStore)
{
    var sw = Stopwatch.StartNew();
    using var operation = power.EnterOperation();
    if (checkBoost && boostStore.Read() is not null)
        throw new BiosException("An ExpressCharge timer is active. Run 'xpsm boost return' before changing charging modes.");
    var result = power.Apply(state, change);
    return (result, sw.ElapsedMilliseconds);
}

void PrintState(PowerState s, ChargeBoostState? boost, long readMs, long? applyMs)
{
    if (json)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            readMs,
            applyMs,
            adminPasswordSet = s.AdminPasswordSet,
            thermal = s.HasThermal ? new
            {
                current = s.ThermalMode,
                available = s.ThermalModes.Select(o => o.Value).ToArray()
            } : null,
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
            boost = new
            {
                active = boost is not null,
                expiresAt = boost?.ExpiresAt,
                returnMode = boost?.EffectiveReturnMode,
                error = string.IsNullOrEmpty(boost?.Error) ? null : boost.Error
            }
        }, jsonOptions));
        return;
    }

    Console.WriteLine($"# read in {readMs} ms");
    if (applyMs is { } ms) Console.WriteLine($"# applied + verified in {ms} ms");
    if (s.AdminPasswordSet)
        Console.WriteLine("warning: BIOS administrator password is set (settings are read-only)");
    Console.WriteLine(s.HasThermal
        ? $"thermal: {s.ThermalMode}   [{string.Join('|', s.ThermalModes.Select(o => o.Value))}]"
        : "thermal: unavailable");
    Console.WriteLine(s.HasCharging
        ? $"charge:  {s.ChargeMode}   [{string.Join('|', s.ChargeModes.Select(o => o.Value))}]"
        : "charge:  unavailable");
    Console.WriteLine(s.HasCustomThresholds
        ? $"custom:  {s.ChargeStart}-{s.ChargeStop}%   (start {s.ChargeStartRange.Min}-{s.ChargeStartRange.Max}, stop {s.ChargeStopRange.Min}-{s.ChargeStopRange.Max})"
        : "custom:  unavailable");
    if (boost is not null)
        Console.WriteLine($"boost:   active (returns to {PowerSettings.ChargeModeLabel(boost.EffectiveReturnMode)} at {boost.ExpiresAt.LocalDateTime:yyyy-MM-dd HH:mm})");
}

static void PrintUsage(TextWriter output)
{
    output.WriteLine("usage: xpsm [status | thermal <mode> | charge <mode> [start stop] | auto status|on|off | boost status|start|return] [--json]");
}
