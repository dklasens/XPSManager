using System.Management;

namespace XpsManager.Core;

public enum FanMode
{
    Auto,
    Custom
}

public sealed record FanChannelReading(int Index, int? Rpm, int? MaxNominalRpm);

public sealed record FanSnapshot(
    bool IsSupported,
    FanMode Mode,
    IReadOnlyList<FanChannelReading> Fans,
    int? TargetRpm = null,
    string? Note = null)
{
    public int? MaxNominalRpm => Fans.Select(f => f.MaxNominalRpm).Where(v => v is > 0).Max();
}

/// <summary>
/// Low-level Dell SMM fan interface (root\dcim\sysman\diagnostics\LegacyDiags).
/// Exposes only fixed getter opcodes and bounded Auto/Custom-RPM control commands; never arbitrary SMM calls.
/// </summary>
public interface IFanClient
{
    IDisposable EnterOperation();
    FanHardwareInfo Probe();
    IReadOnlyList<FanChannelReading> ReadSpeeds(IReadOnlyList<FanChannelSpec> channels);
    void DisableAutoControl();
    void EnableAutoControl();
    void SetFanRpm(int fanIndex, int targetRpm);
}

public sealed record FanChannelSpec(int Index, int? MaxNominalRpm);

/// <summary>
/// Fan writes use Dell SMM diagnostic opcodes whose RPM limits were validated on specific models only.
/// Other Dell models can read fan speeds, but writing requires an explicit opt-in.
/// </summary>
public static class FanSupport
{
    /// <summary>Model identifiers whose fan limits (3,000–8,200 RPM, two fans) were validated on hardware.</summary>
    public static IReadOnlyList<string> VerifiedModels { get; } = ["DA14260"];

    public static bool IsVerified(DeviceInfo device) =>
        VerifiedModels.Any(m => device.Model.Contains(m, StringComparison.OrdinalIgnoreCase));

    public static bool CanWrite(DeviceInfo device, bool allowUnverified) => IsVerified(device) || allowUnverified;

    public const string UnverifiedNote =
        "Fan control is verified on the XPS 14 DA14260 only. Enable “Allow fan control on unverified models” in the App tab to use it here at your own risk.";
}

public sealed record FanHardwareInfo(bool IsSupported, IReadOnlyList<FanChannelSpec> Channels, string? Reason = null);

/// <summary>
/// Controls Dell laptop fans between BIOS automatic control (Auto) and custom target RPM (Custom)
/// using Dell's built-in ACPI-WMI LegacyDiags SMM bridge (0x34a3/0x35a3 + 0x01a3 BH=0x83).
/// Requires administrator elevation.
/// </summary>
public sealed class FanController(IFanClient client)
{
    /// <summary>Minimum allowed manual target RPM to prevent stalling fans under load.</summary>
    public const int MinTargetRpm = 3000;

    /// <summary>
    /// Maximum allowed manual target RPM (matches Fan 1's ~8,230 RPM ceiling on XPS 14 DA14260;
    /// Fan 0 settles at its ~7,040 RPM hardware ceiling when commanded higher).
    /// </summary>
    public const int MaxTargetRpm = 8200;

    /// <summary>Default custom target RPM when first switching to Custom.</summary>
    public const int DefaultTargetRpm = 5400;

    /// <summary>Slider step increment in RPM.</summary>
    public const int TargetRpmStep = 100;

    FanHardwareInfo? _hardware;

    public FanSnapshot Read(FanMode currentMode = FanMode.Auto, int? targetRpm = null)
    {
        using var operation = client.EnterOperation();
        var hw = EnsureProbed();
        if (!hw.IsSupported)
            return new FanSnapshot(false, FanMode.Auto, [], null, hw.Reason ?? "Manual fan control is not available on this firmware.");
        var speeds = client.ReadSpeeds(hw.Channels);
        return new FanSnapshot(true, currentMode, speeds, currentMode == FanMode.Custom ? targetRpm : null);
    }

    public FanSnapshot SetAuto()
    {
        using var operation = client.EnterOperation();
        var hw = EnsureProbed();
        if (!hw.IsSupported)
            throw new BiosException(hw.Reason ?? "Manual fan control is not available on this firmware.");

        client.EnableAutoControl();
        var speeds = client.ReadSpeeds(hw.Channels);
        return new FanSnapshot(true, FanMode.Auto, speeds);
    }

    public FanSnapshot SetCustomRpm(int targetRpm)
    {
        if (targetRpm is < MinTargetRpm or > MaxTargetRpm)
            throw new ArgumentOutOfRangeException(nameof(targetRpm), $"Target fan speed must be between {MinTargetRpm:N0} and {MaxTargetRpm:N0} RPM.");

        using var operation = client.EnterOperation();
        var hw = EnsureProbed();
        if (!hw.IsSupported)
            throw new BiosException(hw.Reason ?? "Manual fan control is not available on this firmware.");

        client.DisableAutoControl();
        try
        {
            foreach (var ch in hw.Channels)
                client.SetFanRpm(ch.Index, targetRpm);
        }
        catch
        {
            // Never leave manual mode active if setting any fan fails.
            try { client.EnableAutoControl(); }
            catch { /* Preserve the original failure. */ }
            throw;
        }

        var speeds = client.ReadSpeeds(hw.Channels);
        return new FanSnapshot(true, FanMode.Custom, speeds, targetRpm);
    }

    /// <summary>
    /// Loop write: sets every fan to <paramref name="targetRpm"/> without reading speeds back. When
    /// <paramref name="enterManual"/> is set, automatic control is disabled first. Any failure restores BIOS control.
    /// </summary>
    public void ApplyRpm(int targetRpm, bool enterManual)
    {
        if (targetRpm is < MinTargetRpm or > MaxTargetRpm)
            throw new ArgumentOutOfRangeException(nameof(targetRpm), $"Target fan speed must be between {MinTargetRpm:N0} and {MaxTargetRpm:N0} RPM.");
        using var operation = client.EnterOperation();
        var hw = EnsureProbed();
        if (!hw.IsSupported)
            throw new BiosException(hw.Reason ?? "Manual fan control is not available on this firmware.");
        try
        {
            if (enterManual) client.DisableAutoControl();
            foreach (var ch in hw.Channels)
                client.SetFanRpm(ch.Index, targetRpm);
        }
        catch
        {
            try { client.EnableAutoControl(); }
            catch { /* Preserve the original failure. */ }
            throw;
        }
    }

    /// <summary>Loop write: returns the fans to BIOS automatic control without reading speeds back.</summary>
    public void RestoreAuto()
    {
        using var operation = client.EnterOperation();
        var hw = EnsureProbed();
        if (!hw.IsSupported) return;
        client.EnableAutoControl();
    }

    FanHardwareInfo EnsureProbed()
    {
        if (_hardware is not null)
            return _hardware;
        var probed = client.Probe();
        // Cache only once confirmed supported; retry if temporarily unavailable or unsupported on first check.
        if (probed.IsSupported)
            _hardware = probed;
        return probed;
    }
}

public sealed class DellFanClient : IFanClient
{
    const string Namespace = @"root\dcim\sysman\diagnostics";
    const string ClassName = "LegacyDiags";
    const uint CmdSignature = 0xfea3;
    const uint CmdSetFanState = 0x01a3;
    const uint CmdGetFanSpeed = 0x02a3;
    const uint CmdGetNominalSpeed = 0x04a3;
    const uint CmdDisableAuto = 0x34a3;
    const uint CmdEnableAuto = 0x35a3;
    const uint SignatureEax = 0x44494147; // "DIAG"
    const uint SignatureEdx = 0x44454c4c; // "DELL"
    const int MaxFanChannels = 4;
    const uint NominalHighState = 2;
    const uint DirectRpmState = 0x83;

    string? _instancePath;

    public IDisposable EnterOperation() => new BiosOperationGate();

    public FanHardwareInfo Probe()
    {
        try
        {
            var path = FindInstancePath();
            if (path is null)
                return new FanHardwareInfo(false, [], "Dell diagnostic fan interface was not found on this machine.");

            using var diags = new ManagementObject(path);
            var sig = Execute(diags, CmdSignature, 0, 0);
            if (sig.Eax != SignatureEax || sig.Edx != SignatureEdx)
                return new FanHardwareInfo(false, [], "Dell diagnostic interface signature did not match.");

            var channels = new List<FanChannelSpec>();
            for (int i = 0; i < MaxFanChannels; i++)
            {
                var speed = Execute(diags, CmdGetFanSpeed, (uint)i, 0);
                if (IsUnsupported(speed.Eax, CmdGetFanSpeed))
                    continue;
                var nom = Execute(diags, CmdGetNominalSpeed, (NominalHighState << 8) | (uint)i, 0);
                int? maxNominal = IsUnsupported(nom.Eax, CmdGetNominalSpeed) ? null : (int)(nom.Eax & 0xffff);
                channels.Add(new FanChannelSpec(i, maxNominal));
            }

            if (channels.Count == 0)
                return new FanHardwareInfo(false, [], "No controllable Dell fan channels were detected.");

            _instancePath = path;
            return new FanHardwareInfo(true, channels);
        }
        catch (BiosException e)
        {
            return new FanHardwareInfo(false, [], e.Message);
        }
    }

    public IReadOnlyList<FanChannelReading> ReadSpeeds(IReadOnlyList<FanChannelSpec> channels)
    {
        using var diags = OpenDiagnostics();
        var readings = new List<FanChannelReading>(channels.Count);
        foreach (var ch in channels)
        {
            var speed = Execute(diags, CmdGetFanSpeed, (uint)ch.Index, 0);
            int? rpm = IsUnsupported(speed.Eax, CmdGetFanSpeed) ? null : (int)(speed.Eax & 0xffff);
            readings.Add(new FanChannelReading(ch.Index, rpm, ch.MaxNominalRpm));
        }
        return readings;
    }

    public void DisableAutoControl()
    {
        using var diags = OpenDiagnostics();
        var res = Execute(diags, CmdDisableAuto, 0, 0);
        if (IsUnsupported(res.Eax, CmdDisableAuto))
            throw new BiosException("This firmware rejected manual fan control (0x34a3 unsupported).");
    }

    public void EnableAutoControl()
    {
        using var diags = OpenDiagnostics();
        var res = Execute(diags, CmdEnableAuto, 0, 0);
        if (IsUnsupported(res.Eax, CmdEnableAuto))
            throw new BiosException("This firmware rejected automatic fan control restore (0x35a3 unsupported).");
    }

    public void SetFanRpm(int fanIndex, int targetRpm)
    {
        if (fanIndex is < 0 or >= MaxFanChannels)
            throw new ArgumentOutOfRangeException(nameof(fanIndex), "Fan index is out of range.");
        if (targetRpm is < FanController.MinTargetRpm or > FanController.MaxTargetRpm)
            throw new ArgumentOutOfRangeException(nameof(targetRpm), $"Target fan speed must be between {FanController.MinTargetRpm} and {FanController.MaxTargetRpm} RPM.");

        using var diags = OpenDiagnostics();
        var ebx = (DirectRpmState << 8) | (uint)fanIndex;
        var res = Execute(diags, CmdSetFanState, ebx, (uint)targetRpm);
        if (IsUnsupported(res.Eax, CmdSetFanState))
            throw new BiosException($"This firmware rejected custom RPM {targetRpm:N0} on fan {fanIndex}.");
    }

    ManagementObject OpenDiagnostics()
    {
        var path = _instancePath ?? FindInstancePath()
            ?? throw new BiosException("Dell diagnostic fan interface was not found on this machine.");
        _instancePath = path;
        return new ManagementObject(path);
    }

    static string? FindInstancePath() => Wmi(() =>
    {
        using var search = new ManagementObjectSearcher(Namespace, $"SELECT * FROM {ClassName}");
        PerformanceEvents.Log.ProviderCall("fan-query");
        using var instances = search.Get();
        var paths = instances.Cast<ManagementObject>().Select(mo => { using (mo) return mo.Path.Path; }).ToArray();
        return paths.Length == 1 ? paths[0] : null;
    });

    static (uint Eax, uint Edx) Execute(ManagementObject diags, uint command, uint ebx, uint ecx)
    {
        // Enforce a fixed allowlist of reviewed SMM opcodes and safe RPM bounds.
        if (command is not (CmdSignature or CmdGetFanSpeed or CmdGetNominalSpeed or CmdDisableAuto or CmdEnableAuto or CmdSetFanState))
            throw new ArgumentException("Unsupported Dell diagnostic command.", nameof(command));
        if (command == CmdSetFanState &&
            ((ebx >> 8) != DirectRpmState || (ebx & 0xff) >= MaxFanChannels ||
             ecx < FanController.MinTargetRpm || ecx > FanController.MaxTargetRpm))
            throw new ArgumentException("Only direct RPM override (0x83) within safe bounds is permitted.", nameof(ebx));

        return Wmi(() =>
        {
            using var input = diags.GetMethodParameters("Execute");
            foreach (var reg in new[] { "Eax", "Ebx", "Ecx", "Edx" })
            {
                input[reg + "Len"] = 4u;
                input[reg + "Val"] = BitConverter.GetBytes(
                    reg == "Eax" ? command :
                    reg == "Ebx" ? ebx :
                    reg == "Ecx" ? ecx : 0u);
            }
            PerformanceEvents.Log.ProviderCall("fan-command");
            using var output = diags.InvokeMethod("Execute", input, WmiTimeouts.Firmware);
            if (output?["EaxVal"] is not byte[] { Length: 4 } eax || output["EdxVal"] is not byte[] { Length: 4 } edx)
                throw new BiosException("Dell diagnostic interface returned a truncated response.");
            return (BitConverter.ToUInt32(eax), BitConverter.ToUInt32(edx));
        });
    }

    static bool IsUnsupported(uint eax, uint command) => (eax & 0xffff) == 0xffff || eax == command;

    static T Wmi<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception e) when (e is UnauthorizedAccessException ||
                                  e is ManagementException { ErrorCode: ManagementStatus.AccessDenied })
        {
            throw new BiosException("Access denied to the Dell fan interface. Run as administrator.", e);
        }
        catch (ManagementException e) when (e.ErrorCode is ManagementStatus.InvalidNamespace or ManagementStatus.InvalidClass)
        {
            throw new BiosException("Dell diagnostic fan interface not found on this machine.", e);
        }
        catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException)
        {
            throw new BiosException("The Dell fan interface could not complete the operation. " + e.Message, e);
        }
    }
}
