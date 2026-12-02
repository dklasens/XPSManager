using System.Windows.Threading;
using XpsManager.Core;

namespace XpsManager.App;

public sealed record ThermalItemViewModel(string Label, string Value, string Detail, bool IsWarm);

/// <summary>
/// Live, read-only readings for the readout band and the Metrics view. Samples power, clocks and battery once a
/// second and EC temperatures every two seconds while the window is open and not minimised; nothing here changes a setting.
/// </summary>
public sealed class TelemetryViewModel : Observable, IDisposable
{
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly BatteryEstimator _estimator = new();
    TelemetrySampler? _sampler;
    TelemetrySample? _s;
    ThermalSnapshot? _thermal;
    IReadOnlyList<ThermalItemViewModel> _temperatures = [];
    string _fanMetrics = "—", _thermalProfileMetrics = "—", _windowsPowerModeMetrics = "—", _powerLinkMetrics = "—";
    string _fanControlMetrics = "—", _fanLoopCost = "";
    readonly History _draw = new(), _package = new(), _cpuTemp = new(), _fan = new();
    int? _fanRpm;
    bool _reading, _disposed, _detailed;
    int _tickCount;
    string? _readError;
    readonly List<Lease> _leases = [];

    public TelemetryViewModel() => _timer.Tick += Tick;

    // A fixture sample, for previews and render checks.
    public TelemetryViewModel(
        TelemetrySample sample,
        ThermalSnapshot? thermal = null,
        string? fanMetrics = null,
        string? thermalProfileMetrics = null,
        string? windowsPowerModeMetrics = null,
        string? powerLinkMetrics = null,
        string? fanControlMetrics = null,
        string? fanLoopCost = null)
    {
        _s = sample;
        if (thermal is not null) ApplyThermal(thermal);
        _fanMetrics = fanMetrics ?? _fanMetrics;
        _thermalProfileMetrics = thermalProfileMetrics ?? _thermalProfileMetrics;
        _windowsPowerModeMetrics = windowsPowerModeMetrics ?? _windowsPowerModeMetrics;
        _powerLinkMetrics = powerLinkMetrics ?? _powerLinkMetrics;
        _fanControlMetrics = fanControlMetrics ?? _fanControlMetrics;
        _fanLoopCost = fanLoopCost ?? _fanLoopCost;
    }

    // ---- Readout band

    public string BatteryPercent => _s?.Power.BatteryPercent is { } p ? $"{p}%" : "—";
    public string PowerSource => _s is null ? "READING…" : _s.Battery.State == "Charging" ? "CHARGING"
        : _s.Power.OnAc switch { true => "ON AC", false => "ON BATTERY", _ => "SOURCE UNKNOWN" };

    public string SourceLine
    {
        get
        {
            if (_s is not { } s) return "READING…";
            if (s.Battery.State == "Charging")
                return BatteryEstimator.TimeToFull(s.Battery) is { } full ? $"CHARGING · FULL IN ~{Duration(full).ToUpperInvariant()}" : "CHARGING";
            if (s.Power.OnAc == true) return "ON AC";
            if (s.Power.OnAc == false)
                return TimeLeft is { } left ? $"ON BATTERY · {Duration(left).ToUpperInvariant()} LEFT" : "ON BATTERY";
            return "SOURCE UNKNOWN";
        }
    }

    public string Package => Watts(_s?.Rapl.PackageW);
    public string CpuTemp => _thermal?.Sensors.FirstOrDefault(s => s.RawType == 0x00) is { } cpu ? $"{cpu.Celsius} °C" : "—";

    // ---- Temperatures

    public IReadOnlyList<ThermalItemViewModel> Temperatures => _temperatures;
    public bool HasTemperatures => _temperatures.Count > 0;
    public bool TemperaturesMissing => _thermal is { IsSupported: false };
    public string TemperatureSource => _thermal is { IsSupported: true } t ? t.Source.ToUpperInvariant() : "";
    public string TemperaturesNote => _thermal?.Note ?? "Temperature sensors are unavailable on this machine.";

    // ---- Cooling & policy (updated by MainViewModel)

    public string FanMetrics => _fanMetrics;
    public string ThermalProfileMetrics => _thermalProfileMetrics;
    public string WindowsPowerModeMetrics => _windowsPowerModeMetrics;
    public string PowerLinkMetrics => _powerLinkMetrics;
    public string FanControlMetrics => _fanControlMetrics;
    public string FanLoopCost => _fanLoopCost;

    public void UpdateSystemContext(string fans, string thermalProfile, string windowsPowerMode, bool linked, string fanControl, string loopCost)
    {
        var linkText = linked ? "Following Windows" : "Manual";
        if (_fanMetrics == fans && _thermalProfileMetrics == thermalProfile && _windowsPowerModeMetrics == windowsPowerMode &&
            _powerLinkMetrics == linkText && _fanControlMetrics == fanControl && _fanLoopCost == loopCost) return;
        (_fanMetrics, _thermalProfileMetrics, _windowsPowerModeMetrics, _powerLinkMetrics, _fanControlMetrics, _fanLoopCost) =
            (fans, thermalProfile, windowsPowerMode, linkText, fanControl, loopCost);
        OnPropertyChanged(nameof(FanMetrics));
        OnPropertyChanged(nameof(ThermalProfileMetrics));
        OnPropertyChanged(nameof(WindowsPowerModeMetrics));
        OnPropertyChanged(nameof(PowerLinkMetrics));
        OnPropertyChanged(nameof(FanControlMetrics));
        OnPropertyChanged(nameof(FanLoopCost));
    }

    // ---- Power

    public string BatteryDrawLabel => _s?.Battery.State == "Charging" ? "Charging at" : "Battery draw";

    public string BatteryValue => _s?.Battery switch
    {
        null => "—",
        { State: "Idle" } => "Idle",
        { Watts: { } w } => Watts(Math.Abs(w)),
        _ => "—"
    };

    public string Cores => Watts(_s?.Rapl.CoresW);
    public string Graphics => Watts(_s?.Rapl.GraphicsW);
    public string Memory => Watts(_s?.Rapl.MemoryW);

    /// <summary>Battery draw not accounted for by the chip or memory: display, SSD, Wi-Fi, fans, losses.</summary>
    public string Everything => _s is { Battery: { State: "Discharging", Watts: { } w }, Rapl: { PackageW: { } pkg, MemoryW: { } mem } }
        ? Watts(Math.Max(0, Math.Abs(w) - pkg - mem))
        : "—";

    // ---- Battery

    TimeSpan? TimeLeft => _s is null ? null : _estimator.TimeLeft(_s.Battery) ?? _s.Power.WindowsEstimate;

    public string TimeLeftText => _s?.Battery.State == "Discharging" && TimeLeft is { } t ? Duration(t) : "—";

    public string TimeLeftDetail
    {
        get
        {
            var windows = _s?.Power.WindowsEstimate is { } w ? $" Windows estimates {Duration(w)}." : "";
            return _estimator.AverageW is { } avg
                ? $"At the last minute's average draw of {avg:0.0} W.{windows}"
                : $"Windows' estimate until this app has {BatteryEstimator.MinCoverage.TotalSeconds:0} s of readings.";
        }
    }

    public string UsedSinceOpened => _s is null ? "—" : $"{_estimator.UsedWh:0.0} Wh";
    public string Capacity => $"{Number(_s?.Battery.RemainingWh)} / {Number(_s?.Battery.FullWh)} Wh";
    public string Cycles => _s?.Battery.Cycles?.ToString() ?? "—";
    public string Health => _s?.Battery.HealthPercent is { } h ? $"{h:0.0}%" : "—";
    public string HealthDetail => _s?.Battery.DesignWh is { } design
        ? $"Full-charge capacity / design capacity ({design:0.0} Wh). Not the current charge."
        : "Design capacity not reported.";
    public string BatterySerial => _s?.Battery.Serial ?? "—";
    public string BatteryPpid => _s?.Battery.Ppid ?? "—";
    public string Note => _readError ?? _s?.Battery.Note ?? "";
    public bool HasNote => Note.Length > 0;

    // ---- Processor

    public string PCoresLabel => _s?.Cpu.PCores is > 0 and var n ? $"P-cores ({n})" : "P-cores";
    public string ECoresLabel => _s?.Cpu.ECores is > 0 and var n ? $"E-cores ({n})" : "E-cores";
    public string PCoreClock => Ghz(_s?.Cpu.PCoreMhz);
    public string ECoreClock => Ghz(_s?.Cpu.ECoreMhz);
    public string Load => _s?.Cpu.LoadPercent is { } l ? $"{l:0}%" : "—";
    double? CpuLimitPercent => _s?.Cpu.LimitPercent is { } p && p < 99.5 ? p : null;
    public bool CpuLimited => CpuLimitPercent is not null;
    public string CpuLimit => _s?.Cpu.LimitPercent is null ? "—" : CpuLimitPercent is { } p ? $"Held to {p:0}%" : "None";

    // ---- Graphics

    public string GpuClock => Mhz(_s?.Gpu.Clocks?.ClockMhz);
    public string GpuClockDetail => _s?.Gpu.Clocks is { } c
        ? $"Requested {Mhz(c.RequestMhz)} · maximum {Mhz(c.MaxMhz)}"
        : "Intel graphics control library not available.";
    public string GpuBusy => _s?.Gpu.BusyPercent is { } b ? _s.Gpu.BusyEngine is { } e ? $"{b:0}% · {e}" : $"{b:0}%" : "—";
    public string MediaClock => Mhz(_s?.Gpu.Clocks?.MediaMhz);
    string? GpuLimitReason => _s?.Gpu.Clocks is { } c ? IntelGraphics.DescribeThrottle(c.Throttle) : null;
    public bool GpuLimited => GpuLimitReason is not null;
    public string GpuLimit => _s?.Gpu.Clocks is null ? "—" : GpuLimitReason ?? "None";

    // ---- Display

    public string Display => _s?.Display is { } d
        ? string.Join(" · ", new[]
            {
                d.RefreshHz is { } hz ? d.Dynamic ? $"Dynamic {hz} Hz" : $"{hz} Hz" : null,
                d.Brightness is { } b ? $"{b}%" : null
            }.Where(x => x is not null)) is { Length: > 0 } text ? text : "—"
        : "—";

    public string DisplayDetail => _s?.Display is { RefreshHz: { } hz } d
        ? d.Dynamic && d.BaseRefreshHz is { } floor
            ? $"Built-in display: {hz} Hz selected with dynamic refresh rate, so Windows drops to {floor} Hz when nothing on screen is moving."
            : $"Built-in display: {hz} Hz refresh rate."
        : "Refresh rate and brightness.";

    // ---- Monitor: pinned figures with 60-second histories

    public string DrawTileLabel => _s?.Battery.State == "Charging" ? "CHARGING AT" : "BATTERY DRAW";
    public IReadOnlyList<double> DrawHistory => _draw.Values;
    public string DrawRange => _draw.Range("0.0", " W");
    public IReadOnlyList<double> PackageHistory => _package.Values;
    public string PackageRange => _package.Range("0.0", " W");
    public IReadOnlyList<double> CpuTempHistory => _cpuTemp.Values;
    public string CpuTempRange => _cpuTemp.Range("0", " °C");
    public string FanRpm => _fanRpm is { } r ? $"{r:N0} RPM" : "—";
    public IReadOnlyList<double> FanHistory => _fan.Values;
    public string FanRange => _fan.Range("N0", "");

    /// <summary>Fan speed comes from the window's own two-second fan read.</summary>
    public void PushFanRpm(int? rpm)
    {
        _fanRpm = rpm;
        if (rpm is { } r) _fan.Add(r);
        OnPropertyChanged(nameof(FanRpm));
        OnPropertyChanged(nameof(FanHistory));
        OnPropertyChanged(nameof(FanRange));
    }

    /// <summary>Fills the histories for previews and render checks.</summary>
    public void SeedHistory(IEnumerable<double> draw, IEnumerable<double> package, IEnumerable<double> cpuTemp, IEnumerable<double> fan, int fanRpm)
    {
        foreach (var v in draw) _draw.Add(v);
        foreach (var v in package) _package.Add(v);
        foreach (var v in cpuTemp) _cpuTemp.Add(v);
        foreach (var v in fan) _fan.Add(v);
        _fanRpm = fanRpm;
        OnPropertyChanged(string.Empty);
    }

    // Group summaries: what each collapsed group would most likely be opened for.
    public string TemperatureSummary => CpuTemp != "—" ? $"CPU {CpuTemp}" : "";
    public string CoolingSummary => FanMetrics;
    public string PowerSummary => BatteryValue != "—" ? BatteryValue : Package;
    public string BatterySummary => TimeLeftText != "—" ? $"{TimeLeftText} left" : Health != "—" ? $"Health {Health}" : "";
    public string ProcessorSummary => CpuLimited ? $"Limited · {CpuLimit}" : PCoreClock;
    public string GraphicsSummary => GpuLimited ? $"Limited · {GpuLimit}" : GpuClock;

    sealed class History
    {
        readonly Queue<double> _values = new();
        double[] _snapshot = [];

        public IReadOnlyList<double> Values => _snapshot;

        public void Add(double value)
        {
            _values.Enqueue(value);
            while (_values.Count > Sparkline.Capacity) _values.Dequeue();
            _snapshot = [.. _values];
        }

        public string Range(string format, string unit) => _snapshot.Length < 2 ? "Last 60 s"
            : $"{_snapshot.Min().ToString(format)}–{_snapshot.Max().ToString(format)}{unit}";
    }

    // ---- Formatting

    static string Watts(double? w) => w is { } v ? $"{v:0.0} W" : "—";
    static string Ghz(double? mhz) => mhz is { } v ? $"{v / 1000:0.0} GHz" : "—";
    static string Mhz(double? mhz) => mhz is { } v ? $"{v:0} MHz" : "—";
    static string Number(double? v) => v is { } n ? $"{n:0.0}" : "—";

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} m" : $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))} m";

    // ---- Sampling

    /// <summary>
    /// One sampler is shared by the window and the quick panel. Each view holds a lease while it is visible; sampling
    /// runs only while some lease is active, and the full sample (counters, GPU, display, sensors) only while a lease
    /// asks for detail, which the window does while Monitor is selected. Otherwise only battery and power are read.
    /// </summary>
    public Lease Acquire(bool detailed)
    {
        var lease = new Lease(this) { Detailed = detailed };
        _leases.Add(lease);
        Update();
        return lease;
    }

    public sealed class Lease(TelemetryViewModel owner) : IDisposable
    {
        internal bool Detailed { get; set; }
        internal bool Paused { get; private set; }
        internal bool Released { get; private set; }

        public void SetDetailed(bool detailed) { if (Detailed == detailed || Released) return; Detailed = detailed; owner.Update(); }

        /// <summary>Stops this view's demand while it is minimised; reading counters every second costs battery too.</summary>
        public void Pause() { if (Paused || Released) return; Paused = true; owner.Update(); }

        public void Resume() { if (!Paused || Released) return; Paused = false; owner.Update(); }

        public void Dispose()
        {
            if (Released) return;
            Released = true;
            owner._leases.Remove(this);
            owner.Update();
        }
    }

    /// <summary>True while some view asks for the full sample (tests).</summary>
    public bool IsDetailed => _detailed;

    /// <summary>True while some view is visible (tests).</summary>
    public bool IsSampling => _timer.IsEnabled;

    void Update()
    {
        if (_disposed) return;
        var active = _leases.Where(l => !l.Paused).ToList();
        var detailed = active.Any(l => l.Detailed);
        var gainedDetail = detailed && !_detailed;
        _detailed = detailed;
        if (active.Count == 0)
        {
            _timer.Stop();
            return;
        }
        // The basic readout changes slowly; the full sample feeds one-second sparklines.
        _timer.Interval = TimeSpan.FromSeconds(detailed ? 1 : 2);
        var starting = !_timer.IsEnabled;
        _timer.Start();
        if (starting || gainedDetail) _ = RefreshAsync(includeThermal: true);
    }

    async void Tick(object? sender, EventArgs e)
    {
        _tickCount++;
        await RefreshAsync(includeThermal: _tickCount % 2 == 0);
    }

    async Task RefreshAsync(bool includeThermal)
    {
        if (_reading || _disposed || !_timer.IsEnabled) return;
        _reading = true;
        try
        {
            if (!_detailed)
            {
                var previous = _s;
                var basic = await Task.Run(() => TelemetrySample.ReadBasic(previous));
                if (_disposed) return;
                _s = basic;
                _readError = null;
                _estimator.Add(basic.At, basic.Battery);
                if (basic.Battery.Watts is { } bw) _draw.Add(Math.Abs(bw));
                OnPropertyChanged(string.Empty);
                return;
            }
            if (_sampler is null)
            {
                var created = await Task.Run(() => new TelemetrySampler());
                if (_disposed) { created.Dispose(); return; }
                _sampler = created;
            }
            var sampler = _sampler;
            var (sample, thermal) = await Task.Run(() => (sampler.Read(), includeThermal ? ThermalSensors.Read() : null));
            if (_disposed) return;
            _s = sample;
            _readError = null;
            _estimator.Add(sample.At, sample.Battery);
            if (thermal is not null) ApplyThermal(thermal);
            if (sample.Battery.Watts is { } w) _draw.Add(Math.Abs(w));
            if (sample.Rapl.PackageW is { } pkg) _package.Add(pkg);
            if (_thermal?.Sensors.FirstOrDefault(t => t.RawType == 0x00) is { } cpu) _cpuTemp.Add(cpu.Celsius);
            OnPropertyChanged(string.Empty);
        }
        catch (Exception e) when (e is System.Management.ManagementException or System.Runtime.InteropServices.COMException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (_disposed) return;
            _s = null; // Do not display stale measurements as current readings.
            _readError = "Live readings unavailable. Retrying automatically. " + e.Message;
            OnPropertyChanged(string.Empty);
        }
        finally { _reading = false; }
    }

    void ApplyThermal(ThermalSnapshot thermal)
    {
        _thermal = thermal;
        _temperatures = thermal.IsSupported
            ? thermal.Sensors.Select(s => new ThermalItemViewModel(s.Label, $"{s.Celsius} °C", s.Detail, s.IsWarm)).ToArray()
            : [];
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= Tick;
        var sampler = _sampler;
        _sampler = null;
        if (sampler is not null) Task.Run(sampler.Dispose);
    }
}
