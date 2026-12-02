using System.Collections.ObjectModel;
using XpsManager.Core;

namespace XpsManager.App;

public sealed record FanChoice(string Label, FanSetting Setting)
{
    public override string ToString() => Label;
}

public sealed record ThermalChoice(string Label, string? Value)
{
    public override string ToString() => Label;
}

/// <summary>One row of the Windows power mode → thermal profile + fans table.</summary>
public sealed class ModeRuleViewModel(WindowsPowerMode mode, AutomationViewModel owner) : Observable
{
    ThermalChoice? _thermal;
    FanChoice? _fan;
    bool _isCurrent;

    public WindowsPowerMode Mode => mode;
    public string Label => WindowsPowerModeClient.Label(mode);
    public bool IsCurrent { get => _isCurrent; set => Set(ref _isCurrent, value); }
    public ObservableCollection<ThermalChoice> ThermalChoices { get; } = [];
    public ObservableCollection<FanChoice> FanChoices { get; } = [];

    public ThermalChoice? Thermal
    {
        get => _thermal;
        set { if (Set(ref _thermal, value) && value is not null && !owner.Loading) owner.SaveRules(); }
    }

    public FanChoice? Fan
    {
        get => _fan;
        set { if (Set(ref _fan, value) && value is not null && !owner.Loading) owner.SaveRules(); }
    }

    internal void SetSilently(ThermalChoice? thermal, FanChoice? fan)
    {
        _thermal = thermal;
        _fan = fan;
        OnPropertyChanged(nameof(Thermal));
        OnPropertyChanged(nameof(Fan));
    }
}

/// <summary>The Automation tab: Windows power mode mapping, fan curves and fan-loop options.</summary>
public sealed class AutomationViewModel : Observable
{
    readonly QuickActions _actions;
    PolicyConfiguration _config = PolicyConfiguration.Default;
    IReadOnlyList<SettingOption> _thermalModes = [];
    string? _selectedCurve;
    IReadOnlyList<FanCurvePoint> _editPoints = [];
    string _editName = "";
    string _curveMessage = "";
    bool _curveMessageIsError;
    string _status = "";
    bool _statusIsError;
    WindowsPowerState? _windows;
    PolicyStatus? _policyStatus;
    FanLoopState? _fanState;
    FanLoopStats? _fanStats;

    public AutomationViewModel(QuickActions actions)
    {
        _actions = actions;
        Rules = new([.. new[] { WindowsPowerMode.BestPowerEfficiency, WindowsPowerMode.Balanced, WindowsPowerMode.BestPerformance, WindowsPowerMode.EnergySaver }
            .Select(m => new ModeRuleViewModel(m, this))]);
        OptimizerInstalled = DellOptimizer.IsInstalled();
    }

    internal bool Loading { get; private set; }

    public ObservableCollection<ModeRuleViewModel> Rules { get; }
    public ObservableCollection<string> CurveNames { get; } = [];
    public bool OptimizerInstalled { get; }

    public bool Link
    {
        get => _config.LinkWindowsPowerMode;
        set
        {
            if (value == _config.LinkWindowsPowerMode) return;
            Save(c => c with { LinkWindowsPowerMode = value }, value ? "Following Windows power mode." : "Windows power mode link turned off.");
        }
    }

    public string LinkDescription => _config.LinkWindowsPowerMode
        ? "Windows is in charge. Each Windows power mode applies the thermal profile and fans you choose here. Home shows the result."
        : "Off. You choose the thermal profile and fans on Home. Turn this on to let the Windows power mode choose them.";

    public bool FanControlAvailable => _actions.Policy.FanControlAvailable;
    public bool FanControlUnavailable => !FanControlAvailable;
    public string FanUnavailableNote => FanSupport.IsVerified(SystemInfo.CurrentDevice)
        ? "Fan control is unavailable: the Dell diagnostic fan interface did not respond."
        : FanSupport.UnverifiedNote;

    public string HostText
    {
        get
        {
            var p = _actions.Policy;
            if (p.ServiceRunning) return "The XPS Manager service applies these rules in the background, even when this window is closed.";
            if (p.ServiceInstalled) return "The XPS Manager service is installed but not running, so these rules apply only while XPS Manager is open or in the tray.";
            return "These rules apply while XPS Manager is open or in the notification area. Install the MSI to run them as a background service.";
        }
    }

    public string WindowsSources => _windows is { } w
        ? $"Windows uses {WindowsPowerModeClient.Label(w.PluggedIn)} when plugged in and {WindowsPowerModeClient.Label(w.OnBattery)} on battery."
        : "";

    public bool FanControlOnBattery
    {
        get => _config.FanControlOnBattery;
        set { if (value != _config.FanControlOnBattery) Save(c => c with { FanControlOnBattery = value }, value ? "Curves also run on battery." : "On battery, the BIOS controls the fans."); }
    }

    public double IntervalSeconds
    {
        get => _config.IntervalSeconds;
        set { var v = (int)Math.Round(value); if (v != _config.IntervalSeconds) Save(c => c with { IntervalSeconds = v }, null); }
    }

    public double BatteryIntervalSeconds
    {
        get => _config.BatteryIntervalSeconds;
        set { var v = (int)Math.Round(value); if (v != _config.BatteryIntervalSeconds) Save(c => c with { BatteryIntervalSeconds = v }, null); }
    }

    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool StatusIsError { get => _statusIsError; private set => Set(ref _statusIsError, value); }

    // ---- Curve editor

    public string? SelectedCurve
    {
        get => _selectedCurve;
        set
        {
            if (!Set(ref _selectedCurve, value)) return;
            var curve = _config.FindCurve(value);
            EditPoints = curve?.Points ?? [];
            EditName = curve?.Name ?? "";
            CurveMessage = "";
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(CanDelete));
            OnPropertyChanged(nameof(CanReset));
            OnPropertyChanged(nameof(EditorLiveRpm));
        }
    }

    public IReadOnlyList<FanCurvePoint> EditPoints
    {
        get => _editPoints;
        set
        {
            if (!Set(ref _editPoints, value)) return;
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(PointsSummary));
        }
    }

    public string EditName
    {
        get => _editName;
        set { if (Set(ref _editName, value ?? "")) OnPropertyChanged(nameof(IsDirty)); }
    }

    public string PointsSummary => string.Join("  ·  ", _editPoints.Select(p => $"{p.TempC}°→{p.Rpm / 1000.0:0.0}k"));

    public bool IsDirty => _config.FindCurve(_selectedCurve) is { } c &&
        (c.Name != _editName.Trim() || !c.Points.SequenceEqual(_editPoints));

    public bool CanAddCurve => _config.Curves.Count < PolicyConfiguration.MaxCurves;
    public bool CanDelete => _selectedCurve is not null && _config.Curves.Count > 1;
    public bool CanReset => FanCurve.Presets.Any(p => p.Name == _selectedCurve);

    public string CurveMessage { get => _curveMessage; private set => Set(ref _curveMessage, value); }
    public bool CurveMessageIsError { get => _curveMessageIsError; private set => Set(ref _curveMessageIsError, value); }

    // ---- Live

    public int? LiveTemp => _fanState?.CpuTempC ?? _policyStatus?.CpuTempC;
    public int? LiveRpm => _fanState?.TargetRpm ?? _policyStatus?.TargetRpm;

    /// <summary>
    /// The live speed dot in the curve editor, shown only while the curve being edited is the one running. Plotting another
    /// curve's speed on it (Turbo's speed on Quiet's graph) looks like the fans are ignoring the curve.
    /// </summary>
    public int? EditorLiveRpm =>
        _selectedCurve is { } name && (_fanState?.Setting.Label ?? _policyStatus?.Fan) == FanSetting.ForCurve(name).Label ? LiveRpm : null;

    public string LoopText
    {
        get
        {
            var state = _fanState?.State ?? _policyStatus?.FanState;
            var setting = _fanState?.Setting.Label ?? _policyStatus?.Fan;
            var stats = _fanStats ?? _policyStatus?.Loop;
            var head = state switch
            {
                FanControlState.Curve => $"Following {setting}",
                FanControlState.Fixed => setting ?? "Fixed speed",
                FanControlState.SafetyBios => "BIOS took over for safety",
                FanControlState.Critical => "Full speed · EC CPU reached 90 °C",
                FanControlState.HandbackPending => "Returning fans to the BIOS · not confirmed yet, retrying",
                _ => setting is null or "BIOS auto" ? "BIOS controls the fans · no polling" : $"{setting} · BIOS in control below the first point"
            };
            if (LiveTemp is { } t && state is FanControlState.Curve or FanControlState.Fixed or FanControlState.Critical) head += $" · EC CPU {t} °C";
            if (LiveRpm is { } rpm && state is FanControlState.Curve or FanControlState.Fixed or FanControlState.Critical) head += $" → {rpm:N0} RPM";
            return head;
        }
    }

    public string LoopCost => (_fanStats ?? _policyStatus?.Loop) is { Samples: > 0 } s
        ? $"Polling every {s.IntervalSeconds} s: median {s.MedianMs:0} ms, p95 {s.P95Ms:0} ms per step" +
          (s.CpuPercent is { } cpu ? $", {cpu:0.00}% of one CPU" : "") + $" · {s.Samples} steps, {s.Writes} writes"
        : "Polling cost appears once a curve or fixed speed is running.";

    // ---- Loading

    public void Load(IReadOnlyList<SettingOption> thermalModes)
    {
        _thermalModes = thermalModes;
        Reload();
    }

    public void Reload()
    {
        Loading = true;
        try
        {
            _config = _actions.Policy.SafeRead();
            _windows = _actions.Windows.ReadState();
            var fanChoices = BuildFanChoices();
            foreach (var row in Rules)
            {
                row.ThermalChoices.Clear();
                row.ThermalChoices.Add(new ThermalChoice("Unchanged", null));
                foreach (var t in _thermalModes) row.ThermalChoices.Add(new ThermalChoice(t.Label, t.Value));
                row.FanChoices.Clear();
                foreach (var f in fanChoices) row.FanChoices.Add(f);
                var rule = _config.Rules.GetValueOrDefault(row.Mode) ?? new ModeRule(null, FanSetting.Auto);
                var resolved = PolicyConfiguration.ResolveThermal(rule.Thermal, _thermalModes.Select(t => t.Value));
                var thermal = row.ThermalChoices.FirstOrDefault(c => string.Equals(c.Value, resolved, StringComparison.OrdinalIgnoreCase))
                    ?? row.ThermalChoices[0];
                var fan = row.FanChoices.FirstOrDefault(c => c.Setting == rule.Fan) ?? AddFixed(row, rule.Fan);
                row.SetSilently(thermal, fan);
                row.IsCurrent = _windows?.Effective == row.Mode;
            }

            var keep = _selectedCurve;
            CurveNames.Clear();
            foreach (var c in _config.Curves) CurveNames.Add(c.Name);
            _selectedCurve = null;
            SelectedCurve = CurveNames.Contains(keep ?? "") ? keep : CurveNames.FirstOrDefault();
        }
        finally { Loading = false; }
        OnPropertyChanged(string.Empty);
    }

    static FanChoice AddFixed(ModeRuleViewModel row, FanSetting setting)
    {
        var choice = new FanChoice(setting.Label, setting);
        if (setting.Kind == FanSettingKind.Fixed) row.FanChoices.Add(choice);
        return row.FanChoices.FirstOrDefault(c => c.Setting == setting) ?? row.FanChoices[0];
    }

    IReadOnlyList<FanChoice> BuildFanChoices()
    {
        var list = new List<FanChoice> { new("BIOS auto", FanSetting.Auto) };
        list.AddRange(_config.Curves.Select(c => new FanChoice(c.Name, FanSetting.ForCurve(c.Name))));
        return list;
    }

    /// <summary>Refreshes the live readout (called by the window's poll).</summary>
    public void UpdateLive()
    {
        _policyStatus = _actions.Policy.Status;
        _fanState = _actions.Policy.LocalFanState;
        _fanStats = _actions.Policy.LocalFanStats;
        var windows = _actions.Windows.ReadState();
        if (windows != _windows)
        {
            _windows = windows;
            foreach (var row in Rules) row.IsCurrent = windows.Effective == row.Mode;
            OnPropertyChanged(nameof(WindowsSources));
        }
        OnPropertyChanged(nameof(LiveTemp));
        OnPropertyChanged(nameof(LiveRpm));
        OnPropertyChanged(nameof(EditorLiveRpm));
        OnPropertyChanged(nameof(LoopText));
        OnPropertyChanged(nameof(LoopCost));
        OnPropertyChanged(nameof(HostText));
    }

    // ---- Saving

    internal void SaveRules()
    {
        // Only the rows changed here are written, so a rule changed elsewhere meanwhile (CLI, tray) is kept.
        var changed = Rules.Select(r => (r.Mode, Rule: new ModeRule(r.Thermal?.Value, r.Fan?.Setting ?? FanSetting.Auto)))
            .Where(x => !Equals(_config.Rules.GetValueOrDefault(x.Mode), x.Rule))
            .ToDictionary(x => x.Mode, x => x.Rule);
        Save(c => c with { Rules = c.Rules.ToDictionary(p => p.Key, p => changed.GetValueOrDefault(p.Key) ?? p.Value) }, "Rules saved.");
    }

    void Save(Func<PolicyConfiguration, PolicyConfiguration> edit, string? message)
    {
        try
        {
            _actions.Policy.Save(edit);
            _config = _actions.Policy.SafeRead();
            StatusIsError = false;
            if (message is not null) Status = message;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidDataException)
        {
            StatusIsError = true;
            Status = "Could not save: " + e.Message;
        }
        OnPropertyChanged(nameof(Link));
        OnPropertyChanged(nameof(LinkDescription));
        OnPropertyChanged(nameof(FanControlOnBattery));
        OnPropertyChanged(nameof(IntervalSeconds));
        OnPropertyChanged(nameof(BatteryIntervalSeconds));
        Changed?.Invoke();
    }

    /// <summary>Raised after any saved change, so the Controls tab can refresh.</summary>
    public event Action? Changed;

    public void SaveCurve()
    {
        if (_config.FindCurve(_selectedCurve) is not { } original) return;
        var name = _editName.Trim();
        var curve = new FanCurve(name, _editPoints.ToArray());
        if (curve.Validate() is { } error) { CurveMessageIsError = true; CurveMessage = error; return; }
        if (name != original.Name && _config.FindCurve(name) is not null) { CurveMessageIsError = true; CurveMessage = $"A curve named {name} already exists."; return; }

        // Renaming updates every rule that used the curve.
        FanSetting Rename(FanSetting s) => s.Kind == FanSettingKind.Curve && s.Curve == original.Name ? FanSetting.ForCurve(name) : s;
        Save(c => c with
        {
            Curves = c.FindCurve(original.Name) is null ? [.. c.Curves, curve] : c.Curves.Select(x => x.Name == original.Name ? curve : x).ToArray(),
            Rules = c.Rules.ToDictionary(p => p.Key, p => p.Value with { Fan = Rename(p.Value.Fan) }),
            ManualFan = Rename(c.ManualFan),
        }, null);
        _selectedCurve = name;
        Reload();
        CurveMessageIsError = false;
        CurveMessage = $"Saved {name}.";
    }

    public void RevertCurve()
    {
        var name = _selectedCurve;
        _selectedCurve = null;
        SelectedCurve = name;
    }

    public void NewCurve()
    {
        if (!CanAddCurve) return;
        var basis = _config.FindCurve(_selectedCurve) ?? FanCurve.Presets[1];
        var name = Enumerable.Range(1, 99).Select(i => $"Custom {i}").First(n => _config.FindCurve(n) is null);
        Save(c => c with { Curves = [.. c.Curves, basis with { Name = name }] }, null);
        _selectedCurve = name;
        Reload();
        CurveMessageIsError = false;
        CurveMessage = $"Created {name} from {basis.Name}. Drag the points, then Save curve.";
    }

    public void DeleteCurve()
    {
        if (!CanDelete || _selectedCurve is not { } name) return;
        // Normalize turns rules that used the deleted curve back into BIOS auto.
        Save(c => c with { Curves = c.Curves.Where(x => x.Name != name).ToArray() }, $"Deleted {name}; rules that used it now leave the fans to the BIOS.");
        _selectedCurve = null;
        Reload();
    }

    public void ResetCurve()
    {
        if (FanCurve.Presets.FirstOrDefault(p => p.Name == _selectedCurve) is not { } preset) return;
        EditPoints = preset.Points;
        EditName = preset.Name;
        CurveMessageIsError = false;
        CurveMessage = "Preset restored. Save curve to keep it.";
    }
}
