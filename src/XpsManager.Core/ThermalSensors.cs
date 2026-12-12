using System.Management;

namespace XpsManager.Core;

public sealed record ThermalReading(
    string Label,
    int Celsius,
    byte RawType,
    string Detail,
    bool IsWarm = false);

public sealed record ThermalSnapshot(
    bool IsSupported,
    string Source,
    IReadOnlyList<ThermalReading> Sensors,
    string? Note = null)
{
    public int? PeakCelsius => Sensors.Count > 0 ? Sensors.Max(s => s.Celsius) : null;
}

/// <summary>
/// Reads live hardware temperatures from Dell's built-in ACPI-WMI DDV interface (root\wmi::DDVWmiMethodFunction)
/// with automatic fallback to Dell SMM LegacyDiags (0x10a3). No third-party kernel drivers required.
/// </summary>
public static class ThermalSensors
{
    const string DdvNamespace = @"root\wmi";
    const string DdvClass = "DDVWmiMethodFunction";
    const string DiagnosticsNamespace = @"root\dcim\sysman\diagnostics";
    const string DiagnosticsClass = "LegacyDiags";
    const uint CmdSignature = 0xfea3;
    const uint CmdGetTemp = 0x10a3;
    const uint SigEax = 0x44494147; // "DIAG"
    const uint SigEdx = 0x44454c4c; // "DELL"

    public static ThermalSnapshot Read()
    {
        if (TryReadDdv() is { IsSupported: true } ddv)
            return ddv;
        if (TryReadSmmFallback() is { IsSupported: true } smm)
            return smm;
        return new ThermalSnapshot(false, "", [], "Temperature sensors are not exposed by this firmware.");
    }

    /// <summary>The Dell EC CPU temperature (DDV type 0x00, or SMM index 0) that fan curves follow; null when unavailable.</summary>
    public static int? ReadCpuCelsius()
    {
        var snapshot = Read();
        return snapshot.IsSupported ? snapshot.Sensors.FirstOrDefault(s => s.RawType == 0x00)?.Celsius : null;
    }

    static ThermalSnapshot? TryReadDdv()
    {
        try
        {
            var scope = new ManagementScope(DdvNamespace);
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT * FROM {DdvClass}"));
            PerformanceEvents.Log.ProviderCall("temperature-query");
            using var results = searcher.Get();
            using var instance = results.Cast<ManagementObject>().FirstOrDefault();
            if (instance is null) return null;

            using var inParams = instance.GetMethodParameters("ThermalSensorInformation");
            inParams["arg2"] = 0u;
            PerformanceEvents.Log.ProviderCall("temperature");
            using var outParams = instance.InvokeMethod("ThermalSensorInformation", inParams, WmiTimeouts.Firmware);
            if (outParams?["RawData"] is not byte[] raw || raw.Length < 5)
                return null;

            var length = raw.Length;
            if (outParams["RawSize"] is not null)
            {
                var declared = Convert.ToInt32(outParams["RawSize"]);
                if (declared is > 0 and <= 4096)
                    length = Math.Min(length, declared);
            }

            var readings = ParseDdvThermalBuffer(raw.AsSpan(0, length));
            return readings.Count > 0
                ? new ThermalSnapshot(true, "Dell EC", readings)
                : null;
        }
        catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    static ThermalSnapshot? TryReadSmmFallback()
    {
        try
        {
            using var gate = new BiosOperationGate();
            var scope = new ManagementScope(DiagnosticsNamespace);
            scope.Connect();
            using var searcher = new ManagementObjectSearcher(scope, new ObjectQuery($"SELECT * FROM {DiagnosticsClass}"));
            PerformanceEvents.Log.ProviderCall("fallback-query");
            using var results = searcher.Get();
            using var instance = results.Cast<ManagementObject>().FirstOrDefault();
            if (instance is null) return null;

            var sig = ExecuteSmm(instance, CmdSignature, 0);
            if (sig.Eax != SigEax || sig.Edx != SigEdx) return null;

            var readings = new List<ThermalReading>();
            var zoneIndex = 0;
            for (var i = 0; i < 10; i++)
            {
                var r = ExecuteSmm(instance, CmdGetTemp, (uint)i);
                if ((r.Eax & 0xffff) == 0xffff || r.Eax == CmdGetTemp) continue;
                var celsius = (int)(sbyte)(r.Eax & 0xff);
                if (celsius is <= 0 or >= 125) continue;
                var isCpu = i == 0;
                var label = isCpu ? "CPU (EC)" : $"Zone {++zoneIndex}";
                var detail = isCpu
                    ? "Dell EC CPU temperature sensor (smoothed firmware reading, not raw core DTS)."
                    : $"Dell SMM thermal sensor index {i}.";
                readings.Add(new ThermalReading(label, celsius, isCpu ? (byte)0x00 : (byte)0x33, detail, IsWarmFor(isCpu ? (byte)0x00 : (byte)0x33, celsius)));
            }

            return readings.Count > 0
                ? new ThermalSnapshot(true, "Dell SMM", readings)
                : null;
        }
        catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException
            or UnauthorizedAccessException or IOException or System.Security.SecurityException or BiosException)
        {
            return null;
        }
    }

    static (uint Eax, uint Edx) ExecuteSmm(ManagementObject instance, uint command, uint ebx)
    {
        if (command is not (CmdSignature or CmdGetTemp))
            throw new ArgumentException("Only thermal sensor getter opcodes are allowed.", nameof(command));

        using var input = instance.GetMethodParameters("Execute");
        SetReg(input, "Eax", command);
        SetReg(input, "Ebx", ebx);
        SetReg(input, "Ecx", 0);
        SetReg(input, "Edx", 0);

        PerformanceEvents.Log.ProviderCall("temperature-fallback");
        using var output = instance.InvokeMethod("Execute", input, WmiTimeouts.Firmware);
        if (output?["EaxVal"] is not byte[] { Length: 4 } eax || output["EdxVal"] is not byte[] { Length: 4 } edx)
            throw new InvalidDataException("Truncated Dell diagnostic response.");
        return (BitConverter.ToUInt32(eax), BitConverter.ToUInt32(edx));
    }

    static void SetReg(ManagementBaseObject input, string name, uint value)
    {
        input[name + "Len"] = 4u;
        input[name + "Val"] = BitConverter.GetBytes(value);
    }

    /// <summary>
    /// Parses Dell Data Vault (DDV) ThermalSensorInformation buffers: sequential 5-byte entries
    /// [type, cur_c, min_c, max_c, reserved] terminated by 0xFF.
    /// </summary>
    public static IReadOnlyList<ThermalReading> ParseDdvThermalBuffer(ReadOnlySpan<byte> raw)
    {
        var readings = new List<ThermalReading>();
        var zoneCount = 0;
        var cpuCount = 0;
        var gpuCount = 0;
        var memCount = 0;
        var ambientCount = 0;
        var vrCount = 0;

        for (var i = 0; i < raw.Length; i += 5)
        {
            var type = raw[i];
            if (type == 0xFF) break;
            if (i + 5 > raw.Length) break;

            var celsius = (int)(sbyte)raw[i + 1];
            if (celsius is <= 0 or >= 125) continue;

            var (label, detail) = DescribeDdvType(type, ref cpuCount, ref gpuCount, ref memCount, ref ambientCount, ref vrCount, ref zoneCount);
            readings.Add(new ThermalReading(label, celsius, type, detail, IsWarmFor(type, celsius)));
        }

        return readings;
    }

    static (string Label, string Detail) DescribeDdvType(
        byte type,
        ref int cpuCount,
        ref int gpuCount,
        ref int memCount,
        ref int ambientCount,
        ref int vrCount,
        ref int zoneCount) => type switch
    {
        0x00 => (cpuCount++ == 0 ? "CPU (EC)" : $"CPU {cpuCount} (EC)",
            "Dell EC CPU temperature sensor (smoothed firmware reading, not raw core DTS)."),
        0x11 => (gpuCount++ == 0 ? "GPU (EC)" : $"GPU {gpuCount} (EC)",
            "Dell EC graphics thermal sensor (type 0x11)."),
        0x22 => (memCount++ == 0 ? "Memory" : $"Memory {memCount}",
            "Dell EC memory thermal sensor (type 0x22)."),
        0x33 => ($"Zone {++zoneCount}",
            "Dell EC board/skin thermal sensor (type 0x33)."),
        0x44 => (ambientCount++ == 0 ? "Ambient" : $"Ambient {ambientCount}",
            "Dell EC internal chassis/ambient sensor (type 0x44)."),
        0x52 => (vrCount++ == 0 ? "Board / VR" : $"Board / VR {vrCount}",
            "Dell EC regulator/board thermal sensor (type 0x52)."),
        _ => ($"Sensor 0x{type:X2}", $"Dell EC thermal sensor (type 0x{type:X2}).")
    };

    static bool IsWarmFor(byte type, int celsius) => type switch
    {
        0x00 or 0x11 => celsius >= 85,
        0x33 or 0x44 => celsius >= 50,
        _ => celsius >= 65
    };
}
