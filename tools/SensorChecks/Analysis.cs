using System.Text.Json;

internal static class Analysis
{
    internal sealed record Metrics(int Samples, double Bias, double MedianAbsoluteError, double P95AbsoluteError,
        double MaximumAbsoluteError, double MeanAbsoluteError, double? Correlation,
        double DirectMin, double DirectMax, double ReferenceMin, double ReferenceMax, double WithinTolerancePercent);
    sealed record Comparison(string Direct, string Reference, string Unit, Metrics All, Metrics? Steady,
        double MedianReferenceAgeSeconds, string Note);

    public static void Run(string directory)
    {
        var samples = File.ReadLines(Path.Combine(directory, "samples.jsonl"))
            .Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => JsonSerializer.Deserialize<PairedSample>(l)!).ToArray();
        if (samples.Length == 0) throw new InvalidDataException("No paired samples to analyse.");
        var references = samples[0].Before.Readings.Where(r => r.Type == 3 ||
            (r.Group.Contains("CPU", StringComparison.OrdinalIgnoreCase) && r.Label is "CPU Package" or "Core Max" or "Core Temperatures")).ToArray();
        var directKeys = samples.SelectMany(s => s.Direct.Readings).Where(r => r.Kind is "fan" or "dell-temperature" or "intel-raw-temperature")
            .Select(r => (r.Kind, r.Index)).Distinct().ToArray();
        var comparisons = new List<Comparison>();
        foreach (var key in directKeys)
        foreach (var reference in references.Where(r => (r.Type == 3) == (key.Kind == "fan")))
        {
            var pairs = new List<(double Direct, double Reference)>();
            var steady = new List<(double Direct, double Reference)>();
            var ages = new List<double>();
            long? previousPoll = null;
            double? previousReference = null;
            foreach (var sample in samples)
            {
                // Do not count multiple direct samples against the same reference publication as independent evidence.
                if (previousPoll == sample.Before.PollTime) continue;
                previousPoll = sample.Before.PollTime;
                var r = sample.Before.Readings.SingleOrDefault(r => r.SensorId == reference.SensorId && r.Instance == reference.Instance && r.ReadingId == reference.ReadingId);
                var d = sample.Direct.Readings.SingleOrDefault(r => r.Kind == key.Kind && r.Index == key.Index);
                double age = sample.Direct.StartedAt.ToUnixTimeMilliseconds() / 1000d - sample.Before.PollTime;
                if (age < 0 || age > Math.Max(4, sample.Before.PeriodMs / 1000d * 2) ||
                    sample.Direct.TotalMs > sample.Before.PeriodMs * 2 || d?.Value is not { } dv || r?.Value is not { } rv) continue;
                pairs.Add((dv, rv)); ages.Add(age);
                double limit = reference.Type == 3 ? 100 : 2;
                if (previousReference is { } previous && Math.Abs(rv - previous) <= limit) steady.Add((dv, rv));
                previousReference = rv;
            }
            if (pairs.Count == 0) continue;
            comparisons.Add(new($"{key.Kind}[{key.Index}]", $"{reference.Group} / {reference.Label}", reference.Unit,
                Calculate(pairs, reference.Type == 3), steady.Count > 0 ? Calculate(steady, reference.Type == 3) : null,
                Percentile(ages, .5), "Numerical agreement does not by itself establish the source as CPU DTS. No offset or scale was fitted."));
        }
        var result = new
        {
            Samples = samples.Length,
            DurationSeconds = (samples[^1].After.At - samples[0].Before.At).TotalSeconds,
            QueryMs = new { Median = Percentile(samples.Select(s => s.Direct.TotalMs), .5), P95 = Percentile(samples.Select(s => s.Direct.TotalMs), .95), Maximum = samples.Max(s => s.Direct.TotalMs) },
            ReferenceChangedDuringRead = samples.Count(s => s.Before.PollTime != s.After.PollTime),
            MissingFanReferences = references.All(r => r.Type != 3),
            DirectChannels = directKeys.Select(key =>
            {
                var readings = samples.SelectMany(s => s.Direct.Readings).Where(r => r.Kind == key.Kind && r.Index == key.Index).ToArray();
                var values = readings.Where(r => r.Value.HasValue).Select(r => r.Value!.Value).ToArray();
                return new
                {
                    Channel = $"{key.Kind}[{key.Index}]", ValidSamples = values.Length,
                    MissingSamples = readings.Length - values.Length, Errors = readings.Count(r => r.Error != null),
                    Minimum = values.Length > 0 ? (double?)values.Min() : null,
                    Maximum = values.Length > 0 ? (double?)values.Max() : null,
                    ZeroSamples = values.Count(v => v == 0),
                    MedianQueryMs = key.Kind == "intel-raw-temperature" ? (double?)null : Percentile(readings.Select(r => r.DurationMs), .5)
                };
            }).ToArray(),
            Comparisons = comparisons.OrderBy(c => c.Reference).ThenBy(c => c.All.MeanAbsoluteError).ToArray()
        };
        File.WriteAllText(Path.Combine(directory, "analysis.json"), JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
        Console.WriteLine($"Analysed {result.Samples} samples, query median {result.QueryMs.Median:F1} ms / p95 {result.QueryMs.P95:F1} ms.");
        if (result.MissingFanReferences) Console.WriteLine("No HWiNFO fan reference is available; fan RPM accuracy remains unverified.");
        foreach (var channel in result.DirectChannels.Where(c => c.Channel.StartsWith("fan[")))
            Console.WriteLine($"{channel.Channel}: responses {channel.Minimum} to {channel.Maximum}, {channel.ZeroSamples} zero samples, {channel.Errors} errors.");
        foreach (var reference in comparisons.Select(c => c.Reference).Distinct())
        {
            Console.WriteLine(reference);
            foreach (var c in comparisons.Where(c => c.Reference == reference).OrderBy(c => c.All.MeanAbsoluteError).Take(3))
                Console.WriteLine($"  {c.Direct}: n={c.All.Samples}, bias={c.All.Bias:F2}, MAE={c.All.MeanAbsoluteError:F2}, p95={c.All.P95AbsoluteError:F2}, within={c.All.WithinTolerancePercent:F1}%, r={c.All.Correlation:F3}");
        }
    }

    internal static Metrics Calculate(IReadOnlyList<(double Direct, double Reference)> pairs, bool fan)
    {
        double meanD = pairs.Average(p => p.Direct), meanR = pairs.Average(p => p.Reference);
        double covariance = pairs.Sum(p => (p.Direct - meanD) * (p.Reference - meanR));
        double denominator = Math.Sqrt(pairs.Sum(p => Math.Pow(p.Direct - meanD, 2)) * pairs.Sum(p => Math.Pow(p.Reference - meanR, 2)));
        var errors = pairs.Select(p => Math.Abs(p.Direct - p.Reference)).ToArray();
        return new(pairs.Count, meanD - meanR, Percentile(errors, .5), Percentile(errors, .95), errors.Max(), errors.Average(),
            denominator > 0 ? covariance / denominator : null,
            pairs.Min(p => p.Direct), pairs.Max(p => p.Direct), pairs.Min(p => p.Reference), pairs.Max(p => p.Reference),
            100d * pairs.Count(p => Math.Abs(p.Direct - p.Reference) <= (fan ? Math.Max(100, Math.Abs(p.Reference) * .05) : 5)) / pairs.Count);
    }

    static double Percentile(IEnumerable<double> values, double fraction)
    {
        var sorted = values.Order().ToArray();
        return sorted[(int)Math.Clamp(Math.Ceiling(fraction * sorted.Length) - 1, 0, sorted.Length - 1)];
    }
}
