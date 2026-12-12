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
        set
        {
            if (Set(ref _thermal, value) && value is not null && !owner.Loading)
                owner.SaveRule(mode, rule => rule with { Thermal = value.Value });
        }
    }

    public FanChoice? Fan
    {
        get => _fan;
        set
        {
            if (Set(ref _fan, value) && value is not null && !owner.Loading)
                owner.SaveRule(mode, rule => rule with { Fan = value.Setting });
        }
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
    FanCurve? _editBase;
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
    }

    internal bool Loading { get; private set; }

    public ObservableCollection<ModeRuleViewModel> Rules { get; }
    public ObservableCollection<string> CurveNames { get; } = [];
    public bool OptimizerInstalled { get; internal set; }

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
    internal void RefreshHost()
    {
        OnPropertyChanged(nameof(HostText));
        OnPropertyChanged(nameof(FanControlAvailable));
        OnPropertyChanged(nameof(FanControlUnavailable));
        OnPropertyChanged(nameof(FanUnavailableNote));
    }
    public bool FanControlUnavailable => !FanControlAvailable;
    public string FanUnavailableNote
    {
        get
        {
            if (_actions.Identity.Value is not { IsCompletedSuccessfully: true } identity) return "Checking fan support…";
            return FanSupport.IsVerified(identity.Result.Item1) ? "Fan control is unavailable. Check the Dell diagnostic interface." : FanSupport.UnverifiedNote;
        }
    }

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
            if (Loading || value is null || value == _selectedCurve) return;
            BeginEdit(value);
        }
    }

    void BeginEdit(string? name)
    {
        _selectedCurve = name;
        _editBase = _config.FindCurve(name);
        EditPoints = _editBase?.Points ?? [];
        EditName = _editBase?.Name ?? "";
        CurveMessage = "";
        CurveMessageIsError = false;
        OnPropertyChanged(nameof(SelectedCurve));
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(CanDelete));
        OnPropertyChanged(nameof(CanReset));
        OnPropertyChanged(nameof(EditorLiveRpm));
    }

    static bool ConflictsWith(PolicyConfiguration latest, FanCurve? basis) => basis is { } original &&
        (latest.FindCurve(original.Name) is not { } current || !original.Points.SequenceEqual(current.Points));

    const string CurveConflict = "This curve changed elsewhere. Revert to load the latest version or save under a new name.";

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

    public bool IsDirty => _editBase is { } c &&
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
            if (LiveRpm is { } rpm && state is FanControlState.Curve or FanControlState.Fixed or FanControlState.Critical) head += $" · target {rpm:N0} RPM";
            return head;
        }
    }

    public string LoopCost => (_fanStats ?? _policyStatus?.Loop) is { Samples: > 0 } s
        ? $"Every {s.IntervalSeconds} s · last {s.Samples} steps · median {s.MedianMs:0} ms · p95 {s.P95Ms:0} ms. " +
          $"Since reset, {s.Writes} writes" +
          (s.CpuPercent is { } cpu ? $" · host process averaged {cpu:0.00}% of one logical CPU." : ".")
        : "Polling cost appears once a curve or fixed speed is running.";

    // ---- Loading

    public void Load(IReadOnlyList<SettingOption> thermalModes)
    {
        _thermalModes = thermalModes;
        Reload();
    }

    public void Reload() => ReloadEditor(preserveDraft: true);

    void ReloadEditor(bool preserveDraft)
    {
        var keepDraft = preserveDraft && IsDirty;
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
            if (!keepDraft)
                BeginEdit(CurveNames.Contains(keep ?? "") ? keep : CurveNames.FirstOrDefault());
            else if (ConflictsWith(_config, _editBase))
            {
                if (keep is not null && !CurveNames.Contains(keep)) CurveNames.Add(keep);
                CurveMessageIsError = true;
                CurveMessage = CurveConflict;
            }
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
    public void UpdateLive(WindowsPowerState? sample = null)
    {
        _fanState = _actions.Policy.LocalFanState;
        _fanStats = _actions.Policy.LocalFanStats;
        // A null local target or temperature must not fall back to a previous host's registry values.
        _policyStatus = _fanState is null ? _actions.Policy.Status : null;
        var windows = sample ?? _actions.Windows.ReadState();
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

    internal void SaveRule(WindowsPowerMode mode, Func<ModeRule, ModeRule> change)
    {
        // A picker can display a fallback for a missing firmware option. Only the touched field is an edit.
        Save(c =>
        {
            var rule = change(c.Rules[mode]);
            PolicyEdits.RequireExistingCurve(c, rule.Fan);
            return c with { Rules = new Dictionary<WindowsPowerMode, ModeRule>(c.Rules) { [mode] = rule } };
        }, "Rules saved.", _ => Reload());
    }

    internal Task PendingSave { get; private set; } = Task.CompletedTask;
    int _queued;
    public bool CanEdit => _queued == 0;

    void Save(Func<PolicyConfiguration, PolicyConfiguration> edit, string? message, Action<bool>? completed = null)
    {
        // Keep delayed slider changes in order even while another process holds the policy mutex.
        _queued++;
        var task = PendingSave = PersistAsync(PendingSave, edit, message, completed);
        OnPropertyChanged(nameof(CanEdit));
        App.RunGuarded(() => task);
    }

    async Task PersistAsync(Task previous, Func<PolicyConfiguration, PolicyConfiguration> edit,
        string? message, Action<bool>? completed)
    {
        try
        {
            await previous;
            var saved = await SaveAsync(edit, message);
            completed?.Invoke(saved);
        }
        finally
        {
            _queued--;
            OnPropertyChanged(nameof(CanEdit));
        }
    }

    async Task<bool> SaveAsync(Func<PolicyConfiguration, PolicyConfiguration> edit, string? message)
    {
        try
        {
            _config = await Task.Run(() => _actions.Policy.Save(edit));
            StatusIsError = false;
            Status = message ?? "";
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidDataException)
        {
            Status = "Could not save: " + e.Message;
            StatusIsError = true;
        }
        OnPropertyChanged(nameof(Link));
        OnPropertyChanged(nameof(LinkDescription));
        OnPropertyChanged(nameof(FanControlOnBattery));
        OnPropertyChanged(nameof(IntervalSeconds));
        OnPropertyChanged(nameof(BatteryIntervalSeconds));
        if (StatusIsError) return false;
        Changed?.Invoke();
        return true;
    }

    void SaveCurveEdit(Func<PolicyConfiguration, PolicyConfiguration> edit, string? selection, string message)
    {
        Save(edit, null, saved =>
        {
            if (saved)
            {
                _selectedCurve = selection;
                ReloadEditor(preserveDraft: false);
            }
            CurveMessageIsError = !saved;
            CurveMessage = saved ? message : Status;
        });
    }

    static PolicyConfiguration AddCurve(PolicyConfiguration latest, FanCurve curve)
    {
        if (latest.Curves.Count >= PolicyConfiguration.MaxCurves) throw new InvalidDataException("No space for another curve.");
        if (latest.FindCurve(curve.Name) is not null) throw new InvalidDataException("That name is already in use.");
        return latest with { Curves = [.. latest.Curves, curve] };
    }

    /// <summary>Raised after any saved change, so the Controls tab can refresh.</summary>
    public event Action? Changed;

    public void SaveCurve()
    {
        if (_editBase is not { } original) return;
        var name = _editName.Trim();
        var curve = new FanCurve(name, _editPoints.ToArray());
        if (curve.Validate() is { } error) { CurveMessageIsError = true; CurveMessage = error; return; }
        if (name != original.Name && _config.FindCurve(name) is not null) { CurveMessageIsError = true; CurveMessage = $"A curve named {name} already exists."; return; }

        // Renaming updates every rule that used the curve.
        FanSetting Rename(FanSetting s) => s.Kind == FanSettingKind.Curve && s.Curve == original.Name ? FanSetting.ForCurve(name) : s;
        SaveCurveEdit(c =>
        {
            if (ConflictsWith(c, original))
                return name == original.Name ? throw new InvalidDataException(CurveConflict) : AddCurve(c, curve);
            if (name != original.Name && c.FindCurve(name) is not null) throw new InvalidDataException("That name is already in use.");
            return c with
            {
                Curves = c.Curves.Select(x => x.Name == original.Name ? curve : x).ToArray(),
                Rules = c.Rules.ToDictionary(p => p.Key, p => p.Value with { Fan = Rename(p.Value.Fan) }),
                ManualFan = Rename(c.ManualFan),
            };
        }, name, $"Saved {name}.");
    }

    public void RevertCurve() => ReloadEditor(preserveDraft: false);

    public void NewCurve()
    {
        if (!CanAddCurve) return;
        var basis = _editBase is null ? FanCurve.Presets[1] : _editBase with { Points = _editPoints.ToArray() };
        var name = Enumerable.Range(1, 99).Select(i => $"Custom {i}").First(n => _config.FindCurve(n) is null);
        var copy = basis with { Name = name };
        if (copy.Validate() is { } error) { CurveMessageIsError = true; CurveMessage = error; return; }
        SaveCurveEdit(c => AddCurve(c, copy), name, $"Created {name} from {basis.Name}. Drag the points, then Save curve.");
    }

    public void DeleteCurve()
    {
        if (!CanDelete || _selectedCurve is not { } name) return;
        // Normalize turns rules that used the deleted curve back into BIOS auto.
        var original = _editBase;
        SaveCurveEdit(c =>
        {
            if (ConflictsWith(c, original) || c.Curves.Count <= 1) throw new InvalidDataException("The saved curves have changed. Refresh before deleting.");
            return c with { Curves = c.Curves.Where(x => x.Name != name).ToArray() };
        }, null, $"Deleted {name}. Rules that used it now leave the fans to the BIOS.");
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
