using System.Windows.Threading;
using XpsManager.Core;

namespace XpsManager.App;

public sealed record ThermalItemViewModel(string Label, string Value, string Detail, bool IsWarm);

/// <summary>
/// Live, read-only readings for the readout band and the Metrics view. Samples battery once a second
/// and hardware temperatures every two seconds while the window is open and not minimised; nothing here changes a setting.
/// </summary>
public sealed class TelemetryViewModel : Observable, IDisposable
{
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly BatteryEstimator _estimator = new();
    TelemetrySample? _s;
    ThermalSnapshot? _thermal;
    IReadOnlyList<ThermalItemViewModel> _temperatures = [];
    string _fanMetrics = "—";
    string _thermalProfileMetrics = "—";
    string _windowsPowerModeMetrics = "—";
    string _powerLinkMetrics = "—";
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
        string? powerLinkMetrics = null)
    {
        _s = sample;
        if (thermal is not null) ApplyThermal(thermal);
        if (fanMetrics is not null) _fanMetrics = fanMetrics;
        if (thermalProfileMetrics is not null) _thermalProfileMetrics = thermalProfileMetrics;
        if (windowsPowerModeMetrics is not null) _windowsPowerModeMetrics = windowsPowerModeMetrics;
        if (powerLinkMetrics is not null) _powerLinkMetrics = powerLinkMetrics;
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

    // ---- Temperatures (Metrics tab)

    public IReadOnlyList<ThermalItemViewModel> Temperatures => _temperatures;
    public bool HasTemperatures => _temperatures.Count > 0;
    public bool TemperaturesMissing => _thermal is { IsSupported: false };
    public string TemperatureSource => _thermal is { IsSupported: true } t ? t.Source.ToUpperInvariant() : "";
    public string TemperaturesNote => _thermal?.Note ?? "Temperature sensors are unavailable on this machine.";

    // ---- Cooling & power summary (Metrics tab, updated by MainViewModel)

    public string FanMetrics => _fanMetrics;
    public string ThermalProfileMetrics => _thermalProfileMetrics;
    public string WindowsPowerModeMetrics => _windowsPowerModeMetrics;
    public string PowerLinkMetrics => _powerLinkMetrics;

    public void UpdateSystemContext(string fans, string thermalProfile, string windowsPowerMode, bool linked)
    {
        var changed = false;
        if (_fanMetrics != fans) { _fanMetrics = fans; changed = true; }
        if (_thermalProfileMetrics != thermalProfile) { _thermalProfileMetrics = thermalProfile; changed = true; }
        if (_windowsPowerModeMetrics != windowsPowerMode) { _windowsPowerModeMetrics = windowsPowerMode; changed = true; }
        var linkText = linked ? "Linked" : "Independent";
        if (_powerLinkMetrics != linkText) { _powerLinkMetrics = linkText; changed = true; }
        if (changed)
        {
            OnPropertyChanged(nameof(FanMetrics));
            OnPropertyChanged(nameof(ThermalProfileMetrics));
            OnPropertyChanged(nameof(WindowsPowerModeMetrics));
            OnPropertyChanged(nameof(PowerLinkMetrics));
        }
    }

    // ---- Battery details (Metrics tab)

    public string BatterySerial => _s?.Battery.Serial ?? "—";
    public string BatteryPpid => _s?.Battery.Ppid ?? "—";

    public string BatteryValue => _s?.Battery switch
    {
        null => "—",
        { State: "Idle" } => "Idle",
        { Watts: { } w } => Watts(Math.Abs(w)),
        _ => "—"
    };

    public string BatteryDrawLabel => _s?.Battery.State == "Charging" ? "Charging at" : "Battery draw";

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
    public string Note => _readError ?? _s?.Battery.Note ?? "";
    public bool HasNote => Note.Length > 0;

    // ---- Formatting

    static string Watts(double? w) => w is { } v ? $"{v:0.0} W" : "—";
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
            var (sample, thermal) = await Task.Run(() =>
            {
                var s = TelemetrySample.Read();
                var t = includeThermal ? ThermalSensors.Read() : null;
                return (s, t);
            });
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
    }
}
