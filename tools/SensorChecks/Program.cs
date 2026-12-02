using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

internal sealed record PairedSample(int Sequence, string Phase, ReferenceSnapshot Before, PlatformSnapshot Direct, ReferenceSnapshot After);

internal static class Program
{
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    static int Main(string[] args)
    {
        try
        {
            if (args is ["--self-test"]) { ParserChecks.Run(); return 0; }
            if (args is ["--analyse", var directory]) { Analysis.Run(directory); return 0; }
            if (args is ["--inventory", var inventory])
            {
                var snapshot = HwInfo.Read();
                File.WriteAllText(inventory, JsonSerializer.Serialize(snapshot, Json));
                Console.WriteLine($"HWiNFO: {snapshot.Readings.Length} temperature/fan readings; period {snapshot.PeriodMs} ms.");
                foreach (var item in snapshot.Readings.Where(r => r.Type == 3 || r.Group.Contains("CPU", StringComparison.OrdinalIgnoreCase)))
                    Console.WriteLine($"{item.Group} / {item.Label}: {item.Value} {item.Unit} [0x{item.SensorId:x}:{item.Instance}:0x{item.ReadingId:x}]");
                return 0;
            }
            if (args is ["--capture", var output, var duration, var mode] && int.TryParse(duration, out int seconds) &&
                seconds is >= 30 and <= 600 && mode is "idle" or "exercise")
            {
                Capture(Path.GetFullPath(output), seconds, mode == "exercise");
                return 0;
            }
            Console.Error.WriteLine("Usage: SensorChecks --self-test | --inventory output.json | --capture output-directory 180 idle|exercise | --analyse directory");
            return 2;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    static void Capture(string output, int seconds, bool exercise)
    {
        Directory.CreateDirectory(output);
        var samplesPath = Path.Combine(output, "samples.jsonl");
        using var writer = new StreamWriter(new FileStream(samplesPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        using var load = new BoundedLoad();
        try
        {
            var inventory = HwInfo.Read();
            var dts = inventory.Readings.Where(IsDtsPackage).ToArray();
            if (dts.Length != 1 || dts[0].Value is null) throw new InvalidDataException("Expected one live DTS / CPU Package reference; no load was started.");
            File.WriteAllText(Path.Combine(output, "inventory.json"), JsonSerializer.Serialize(inventory, Json));
            using var sensors = new PlatformSensors();
            var timer = Stopwatch.StartNew();
            int sequence = 0;
            bool temperatureAbort = false;
            double mainThreadCpuStart = ThreadCpuMilliseconds();
            long previousPoll = inventory.PollTime;
            while (timer.Elapsed.TotalSeconds < seconds)
            {
                // Wait for a new publication instead of repeatedly comparing against
                // a reference nearly one full polling interval older than our query.
                var before = HwInfo.Read();
                while (before.PollTime == previousPoll && timer.Elapsed.TotalSeconds < seconds)
                {
                    Thread.Sleep(50);
                    before = HwInfo.Read();
                }
                if (timer.Elapsed.TotalSeconds >= seconds) break;
                previousPoll = before.PollTime;
                double elapsed = timer.Elapsed.TotalSeconds;
                string phase = !exercise ? "idle" : elapsed < seconds * .25 ? "baseline"
                    : elapsed < seconds * .40 ? "light-load" : elapsed < seconds * .65 ? "moderate-load" : "recovery";
                double? reference = before.Readings.SingleOrDefault(IsDtsPackage)?.Value;
                if (reference is null || reference >= 90) temperatureAbort = true;
                load.ActiveWorkers = temperatureAbort ? 0 : phase == "light-load" ? 1 : phase == "moderate-load" ? 2 : 0;
                var direct = sensors.Read();
                var after = HwInfo.Read();
                var sample = new PairedSample(sequence++, temperatureAbort ? "load-stopped" : phase, before, direct, after);
                writer.WriteLine(JsonSerializer.Serialize(sample));
                writer.Flush();
                if (sequence % 10 == 0) Console.WriteLine($"Sample {sequence}: {sample.Phase}, DTS={reference}, direct read={direct.TotalMs:F1} ms");
            }
            load.ActiveWorkers = 0;
            File.WriteAllText(Path.Combine(output, "capture-summary.json"), JsonSerializer.Serialize(new
            {
                Samples = sequence, DurationSeconds = timer.Elapsed.TotalSeconds,
                MainThreadCpuMs = ThreadCpuMilliseconds() - mainThreadCpuStart,
                LoadWasRequested = exercise, TemperatureAbort = temperatureAbort,
                Sampling = "After each new HWiNFO publication, detected with 50 ms checks.",
                MaximumLoadWorkers = 2,
                Note = "Main-thread CPU excludes workload threads and work in WMI/firmware/other processes."
            }, Json));
        }
        catch (Exception e)
        {
            load.ActiveWorkers = 0;
            File.WriteAllText(Path.Combine(output, "error.txt"), e.ToString());
            throw;
        }
    }

    static bool IsDtsPackage(ReferenceReading r) => r.Type == 1 && r.Group.EndsWith(": DTS", StringComparison.OrdinalIgnoreCase)
        && r.Label.Equals("CPU Package", StringComparison.OrdinalIgnoreCase);

    static double ThreadCpuMilliseconds()
    {
        return GetThreadTimes(new IntPtr(-2), out _, out _, out long kernel, out long user) ? (kernel + user) / 10000d : double.NaN;
    }
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetThreadTimes(IntPtr thread, out long created, out long exited, out long kernel, out long user);
}

internal sealed class BoundedLoad : IDisposable
{
    readonly CancellationTokenSource _stop = new();
    readonly Thread[] _threads;
    int _workers;
    long _leaseUntil;
    double _sink;
    public int ActiveWorkers
    {
        set
        {
            // A blocked provider must not leave the workload running without fresh
            // temperature checks. The capture loop renews this six-second lease.
            Volatile.Write(ref _leaseUntil, Stopwatch.GetTimestamp() + 6 * Stopwatch.Frequency);
            Volatile.Write(ref _workers, Math.Clamp(value, 0, _threads.Length));
        }
    }

    public BoundedLoad()
    {
        _threads = Enumerable.Range(0, Math.Min(2, Environment.ProcessorCount)).Select(i => new Thread(() => Work(i))
        { IsBackground = true, Name = "SensorValidationLoad", Priority = ThreadPriority.BelowNormal }).ToArray();
        foreach (var thread in _threads) thread.Start();
    }

    void Work(int index)
    {
        while (!_stop.IsCancellationRequested)
        {
            bool active = index < Volatile.Read(ref _workers) && Stopwatch.GetTimestamp() < Volatile.Read(ref _leaseUntil);
            if (active)
            {
                var watch = Stopwatch.StartNew();
                double sum = 0;
                while (watch.ElapsedMilliseconds < 50 && !_stop.IsCancellationRequested)
                    for (int i = 1; i < 1000; i++) sum += Math.Sqrt(i);
                Volatile.Write(ref _sink, sum);
            }
            Thread.Sleep(active ? 1 : 50);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        foreach (var thread in _threads) thread.Join(1000);
        _stop.Dispose();
    }
}
