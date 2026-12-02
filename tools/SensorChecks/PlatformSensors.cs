using System.Diagnostics;
using System.Management;

internal sealed record DirectReading(string Kind, int Index, double? Value, uint? Raw, double DurationMs, string? Error = null);
internal sealed record PlatformSnapshot(DateTimeOffset StartedAt, DateTimeOffset FinishedAt, double TotalMs, DirectReading[] Readings);

internal sealed class PlatformSensors : IDisposable
{
    readonly ManagementObject _diagnostics;
    readonly int[] _temperatures;

    public PlatformSensors()
    {
        using var search = new ManagementObjectSearcher(@"root\dcim\sysman\diagnostics", "SELECT * FROM LegacyDiags");
        using var instances = search.Get();
        var paths = instances.Cast<ManagementObject>().Select(x => { using (x) return x.Path.Path; }).ToArray();
        if (paths.Length != 1) throw new InvalidDataException("Expected exactly one Dell diagnostic interface.");
        _diagnostics = new ManagementObject(paths[0]);
        var signature = Execute(0xfea3, 0);
        if (signature.Eax != 0x44494147 || signature.Edx != 0x44454c4c)
        { _diagnostics.Dispose(); throw new InvalidDataException("Dell diagnostic signature did not match."); }
        var discovered = new List<int>();
        // Bounded one-time discovery; ongoing reads use only sensors which returned plausible values.
        for (int i = 0; i < 10; i++)
            if (ReadOne("dell-temperature", i).Value is > 0 and < 130) discovered.Add(i);
        _temperatures = discovered.ToArray();
    }

    (uint Eax, uint Edx) Execute(uint command, int index)
    {
        if (command is not (0xfea3 or 0x02a3 or 0x10a3)) throw new ArgumentException("Only sensor getter commands are allowed.");
        using var input = _diagnostics.GetMethodParameters("Execute");
        foreach (var register in new[] { "Eax", "Ebx", "Ecx", "Edx" })
        {
            input[register + "Len"] = 4u;
            input[register + "Val"] = BitConverter.GetBytes(register == "Eax" ? command : register == "Ebx" ? (uint)index : 0u);
        }
        using var output = _diagnostics.InvokeMethod("Execute", input, null);
        if (output?["EaxVal"] is not byte[] { Length: 4 } eax || output["EdxVal"] is not byte[] { Length: 4 } edx)
            throw new InvalidDataException("Truncated Dell diagnostic response.");
        return (BitConverter.ToUInt32(eax), BitConverter.ToUInt32(edx));
    }

    DirectReading ReadOne(string kind, int index)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            uint command = kind == "fan" ? 0x02a3u : 0x10a3u;
            var response = Execute(command, index);
            double? value = (response.Eax & 0xffff) == 0xffff || response.Eax == command ? null
                : kind == "fan" ? response.Eax & 0xffff : response.Eax & 0xff;
            if (kind != "fan" && value is not (> 0 and < 130)) value = null;
            return new(kind, index, value, response.Eax, watch.Elapsed.TotalMilliseconds);
        }
        catch (Exception e) { return new(kind, index, null, null, watch.Elapsed.TotalMilliseconds, e.Message); }
    }

    public PlatformSnapshot Read()
    {
        var at = DateTimeOffset.UtcNow;
        var watch = Stopwatch.StartNew();
        var values = new List<DirectReading> { ReadOne("fan", 0), ReadOne("fan", 1) };
        values.AddRange(_temperatures.Select(i => ReadOne("dell-temperature", i)));
        var intelWatch = Stopwatch.StartNew();
        try
        {
            using var search = new ManagementObjectSearcher(@"root\wmi", "SELECT InstanceName, Active, Temperature FROM EsifDeviceInformation");
            using var results = search.Get();
            foreach (ManagementObject instance in results)
                using (instance)
                {
                    string name = instance["InstanceName"] as string ?? "";
                    if (!int.TryParse(name[(name.LastIndexOf('_') + 1)..], out var index)) continue;
                    double raw = Convert.ToDouble(instance["Temperature"]);
                    values.Add(new("intel-raw-temperature", index,
                        Convert.ToBoolean(instance["Active"]) && raw is > 0 and < 130 ? raw : null, null, 0));
                }
        }
        catch (Exception e) { values.Add(new("intel-query", -1, null, null, intelWatch.Elapsed.TotalMilliseconds, e.Message)); }
        values.Add(new("intel-query-ms", -1, intelWatch.Elapsed.TotalMilliseconds, null, intelWatch.Elapsed.TotalMilliseconds));
        return new(at, DateTimeOffset.UtcNow, watch.Elapsed.TotalMilliseconds, values.ToArray());
    }

    public void Dispose() => _diagnostics.Dispose();
}
