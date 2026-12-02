using System.Diagnostics;
using XpsManager.Core;

/// <summary>
/// `--telemetry-bench [samples]`: the review's sampler measurement (finding 9). Reads the basic sample (battery and power
/// source: quick panel, Home, Settings) and the full sample (Monitor) once a second, and reports process CPU as a share
/// of one logical processor and managed allocation per sample.
/// </summary>
internal static class TelemetryBench
{
    public static void Run(int samples)
    {
        Measure("basic (quick panel, Home, Settings)", samples, () =>
        {
            TelemetrySample? last = null;
            return () => last = TelemetrySample.ReadBasic(last);
        });
        Measure("full (Monitor)", samples, () =>
        {
            var sampler = new TelemetrySampler();
            return () => { sampler.Read(); ThermalSensors.Read(); };
        });
    }

    static void Measure(string label, int samples, Func<Action> setup)
    {
        var read = setup();
        read(); // Warm up: first reads open counters and WMI connections.
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < samples; i++)
        {
            var started = clock.Elapsed;
            read();
            var wait = TimeSpan.FromSeconds(i + 1) - clock.Elapsed;
            if (wait > TimeSpan.Zero) Thread.Sleep(wait);
            _ = started;
        }
        process.Refresh();
        var cpuPercent = (process.TotalProcessorTime - cpu).TotalMilliseconds / clock.Elapsed.TotalMilliseconds * 100;
        var perSample = (GC.GetTotalAllocatedBytes(precise: true) - allocated) / (double)samples / 1024;
        Console.WriteLine($"{label}: {samples} samples over {clock.Elapsed.TotalSeconds:0} s · CPU {cpuPercent:0.00}% of one logical processor · {perSample:0.0} KiB managed allocation per sample · working set {process.WorkingSet64 / 1048576.0:0.0} MiB");
    }
}
