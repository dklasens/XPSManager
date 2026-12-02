using System.Diagnostics;
using System.Security.Principal;
using XpsManager.Core;

/// <summary>
/// On-device measurement of the fan loop's polling cost (run elevated):
///   dotnet run --project tools/TelemetryChecks -c Release -- --fan-bench 120 [curve] [interval]
/// Phase 1 measures a quiet baseline (no SMM/EC access), phase 2 runs the real loop with the chosen curve
/// (default Balanced). Fans return to BIOS control when the bench ends, including on Ctrl+C.
/// Reports step duration, process CPU and average CPU package power (Intel RAPL) for each phase.
/// </summary>
internal static class FanBench
{
    public static void Run(int seconds, string curveName, int interval)
    {
        using (var id = WindowsIdentity.GetCurrent())
            if (!new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Run the fan bench from an elevated terminal.");
        var device = SystemInfo.CurrentDevice;
        if (!FanSupport.IsVerified(device))
            throw new InvalidOperationException($"Fan bench is limited to verified models; this is {device.Model}.");
        var curve = FanCurve.Presets.FirstOrDefault(c => string.Equals(c.Name, curveName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown preset {curveName}. Use Quiet, Balanced or Turbo.");

        Console.WriteLine($"Device {device.Model}, BIOS {device.BiosVersion}. Phase length {seconds} s, interval {interval} s, curve {curve.Name}.");
        using var sampler = new TelemetrySampler();
        sampler.Read();

        var baseline = Phase("baseline (no polling)", seconds, sampler, null);

        var loop = new FanCurveLoop(new DellFanLoopHardware(new FanController(new DellFanClient())), (m, e) => Console.WriteLine((e ? "! " : "  ") + m));
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; loop.Dispose(); Environment.Exit(130); };
        FanLoopStats? stats;
        PhaseResult running;
        try
        {
            loop.Apply(FanSetting.ForCurve(curve.Name), curve, interval);
            running = Phase($"{curve.Name} curve loop", seconds, sampler, loop);
            stats = loop.Stats();
        }
        finally
        {
            loop.Dispose(); // Returns the fans to BIOS control.
        }

        // A direct measurement of the per-step reads, independent of the loop's own accounting.
        var reads = new List<double>();
        for (var i = 0; i < 20; i++)
        {
            var sw = Stopwatch.StartNew();
            ThermalSensors.ReadCpuCelsius();
            reads.Add(sw.Elapsed.TotalMilliseconds);
            Thread.Sleep(250);
        }
        reads.Sort();

        Console.WriteLine();
        Console.WriteLine("Results");
        Console.WriteLine($"  EC CPU temperature read: median {reads[reads.Count / 2]:0.0} ms, max {reads[^1]:0.0} ms (20 reads)");
        if (stats is { } s)
            Console.WriteLine($"  Loop step: median {s.MedianMs:0.0} ms, p95 {s.P95Ms:0.0} ms, max {s.MaxMs:0.0} ms over {s.Samples} steps, {s.Writes} fan writes, process CPU {s.CpuPercent:0.000}% of one core");
        Console.WriteLine($"  Package power: baseline {baseline.PackageW:0.00} W, loop {running.PackageW:0.00} W (difference {running.PackageW - baseline.PackageW:+0.00;-0.00} W; noisy, repeat for confidence)");
        Console.WriteLine($"  EC CPU during loop: {running.MinTemp}-{running.MaxTemp} °C");
        Console.WriteLine("Fans are back under BIOS control.");
    }

    sealed record PhaseResult(double PackageW, int? MinTemp, int? MaxTemp);

    static PhaseResult Phase(string name, int seconds, TelemetrySampler sampler, FanCurveLoop? loop)
    {
        Console.WriteLine($"Phase: {name}…");
        var watts = new List<double>();
        int? min = null, max = null;
        var end = Stopwatch.StartNew();
        while (end.Elapsed.TotalSeconds < seconds)
        {
            Thread.Sleep(1000);
            if (sampler.Read().Rapl.PackageW is { } w) watts.Add(w);
            if (loop?.State.CpuTempC is { } t) { min = Math.Min(min ?? t, t); max = Math.Max(max ?? t, t); }
        }
        return new PhaseResult(watts.Count > 0 ? watts.Average() : double.NaN, min, max);
    }
}
