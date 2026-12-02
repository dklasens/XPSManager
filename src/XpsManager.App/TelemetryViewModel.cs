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
    bool _reading, _disposed, _paused;
    int _tickCount;
    string? _readError;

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

    // ---- Formatting

    static string Watts(double? w) => w is { } v ? $"{v:0.0} W" : "—";
    static string Ghz(double? mhz) => mhz is { } v ? $"{v / 1000:0.0} GHz" : "—";
    static string Mhz(double? mhz) => mhz is { } v ? $"{v:0} MHz" : "—";
    static string Number(double? v) => v is { } n ? $"{n:0.0}" : "—";

    public static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} m" : $"{Math.Max(1, (int)Math.Round(t.TotalMinutes))} m";

    // ---- Sampling

    public async Task StartAsync()
    {
        await RefreshAsync(includeThermal: true);
        if (!_disposed && !_paused) _timer.Start();
    }

    /// <summary>Stop sampling while minimised; reading counters every second costs battery too.</summary>
    public void Pause() { _paused = true; _timer.Stop(); }

    public void Resume()
    {
        _paused = false;
        if (_disposed || _timer.IsEnabled) return;
        _timer.Start();
        _ = RefreshAsync(includeThermal: true);
    }

    async void Tick(object? sender, EventArgs e)
    {
        _tickCount++;
        await RefreshAsync(includeThermal: _tickCount % 2 == 0);
    }

    async Task RefreshAsync(bool includeThermal)
    {
        if (_reading || _disposed || _paused) return;
        _reading = true;
        try
        {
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
