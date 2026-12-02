using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Threading;
using XpsManager.Core;

namespace XpsManager.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class OptionViewModel(SettingOption option, bool isActive, Action<OptionViewModel> onSelected) : Observable
{
    bool _isSelected = isActive;

    public string Value => option.Value;
    public string Label => option.Label;
    public string Description => option.Description;

    /// <summary>What the BIOS (or the policy) currently has in force.</summary>
    public bool IsActive { get; } = isActive;

    /// <summary>Screen readers get the "active" marker the cobalt square shows visually.</summary>
    public string AutomationStatus => IsActive ? "Active" : "";

    /// <summary>What the user has picked in the UI.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set { if (Set(ref _isSelected, value) && value) onSelected(this); }
    }
}

/// <summary>The Controls tab plus the readout band. Charging is edited then written; thermal and fans apply immediately.</summary>
public sealed class MainViewModel : Observable, IDisposable
{
    const string FanAuto = "auto", FanFixed = "fixed", FanCurvePrefix = "curve:";

    readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer _fanDebounce = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly QuickActions _actions;
    PowerState? _state;
    FanController? _fanReader;
    FanSnapshot? _fanState;
    FanSetting _fanSetting = FanSetting.Auto;
    double _targetFanRpm = FanController.DefaultTargetRpm;
    WindowsPowerMode? _windowsPowerMode;
    bool _link;
    bool _isBusy;
    bool _isApplying;
    bool _isSwitching;
    bool _isLoaded;
    bool _polling;
    bool _pollPaused;
    bool _disposed;
    int _thermalRecheck;
    string _status = "Reading BIOS settings…";
    bool _statusIsError;
    double _chargeStart, _chargeStop;
    int _startMin, _startMax = 100, _stopMin, _stopMax = 100;

    public MainViewModel(QuickActions actions, UpdateCoordinator updates)
    {
        _actions = actions;
        Updates = updates;
        Automation = new AutomationViewModel(actions);
        AppTab = new AppTabViewModel(actions, updates);
        Automation.Changed += () => { ReadFanSetting(); PopulateFanOptions(); Refresh(); };
        AppTab.FanPermissionChanged += () => { _actions.Policy.Reconcile(); Automation.Reload(); PopulateFanOptions(); Refresh(); };
        _actions.Policy.Changed += () => OnPropertyChanged(nameof(HostSummary));
        _pollTimer.Tick += PollTimer_Tick;
        _fanDebounce.Tick += FanDebounce_Tick;
    }

    public AutomationViewModel Automation { get; }
    public AppTabViewModel AppTab { get; }
    public UpdateCoordinator Updates { get; }

    public string AppVersion => Updates.CurrentVersion;

    public bool AdminPasswordSet => _state?.AdminPasswordSet ?? false;
    public bool HasCharging => _state?.HasCharging ?? false;
    public bool HasCustomThresholds => _state?.HasCustomThresholds ?? false;
    public bool ChargingMissing => _state is not null && !HasCharging;

    public bool HasThermal => _state?.HasThermal ?? false;
    public bool ThermalMissing => _state is not null && !HasThermal;

    /// <summary>Fans respond and XPS Manager may write them on this model.</summary>
    public bool HasFans => (_fanState?.IsSupported ?? false) && _actions.Policy.FanControlAvailable;
    public bool FansMissing => _fanState is not null && !HasFans;
    public string FansMissingNote => _fanState is { IsSupported: false } f
        ? f.Note ?? "Manual fan control is not available on this firmware."
        : FanSupport.UnverifiedNote;
    public bool IsFixedFan => HasFans && _fanSetting.Kind == FanSettingKind.Fixed;
    public int FanMinRpm => FanController.MinTargetRpm;
    public int FanMaxRpm => FanController.MaxTargetRpm;
    public int FanRpmStep => FanController.TargetRpmStep;

    public bool CanEditCharging => !IsBusy && !_isSwitching && HasCharging && !AdminPasswordSet;
    public bool CanEditThermal => !IsBusy && !_isSwitching && HasThermal && !AdminPasswordSet;
    public bool CanEditFans => !IsBusy && !_isSwitching && HasFans;
    public bool CanLinkWindowsPower => CanEditThermal && _windowsPowerMode is not null;

    /// <summary>Follow the Windows power mode (Windows is the source of truth).</summary>
    public bool LinkWindowsPowerMode
    {
        get => _link;
        set
        {
            if (_link == value) return;
            _link = value;
            RunAction(() => _actions.SetLink(value), reread: value);
        }
    }

    public double TargetFanRpm
    {
        get => _targetFanRpm;
        set
        {
            var snapped = FanCurve.Snap(value);
            if (!Set(ref _targetFanRpm, snapped)) return;
            OnPropertyChanged(nameof(TargetFanRpmLabel));
            if (_fanSetting.Kind == FanSettingKind.Fixed && HasFans)
            {
                _fanDebounce.Stop();
                _fanDebounce.Start();
            }
        }
    }

    public string TargetFanRpmLabel => $"{(int)TargetFanRpm:N0}";

    public DeviceInfo Device { get; } = SystemInfo.CurrentDevice;

    /// <summary>Live readings for the readout band and the Metrics view.</summary>
    public TelemetryViewModel Live { get; } = new();

    public ObservableCollection<OptionViewModel> ChargeOptions { get; } = [];
    public ObservableCollection<OptionViewModel> ThermalOptions { get; } = [];
    public ObservableCollection<OptionViewModel> FanOptions { get; } = [];

    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) Refresh(); } }
    public bool IsLoaded { get => _isLoaded; private set => Set(ref _isLoaded, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool StatusIsError { get => _statusIsError; private set => Set(ref _statusIsError, value); }

    public int StartMin { get => _startMin; private set => Set(ref _startMin, value); }
    public int StartMax { get => _startMax; private set => Set(ref _startMax, value); }
    public int StopMin { get => _stopMin; private set => Set(ref _stopMin, value); }
    public int StopMax { get => _stopMax; private set => Set(ref _stopMax, value); }

    // Keep stop at least MinChargeGap above start by nudging the other slider.
    public double ChargeStart
    {
        get => _chargeStart;
        set
        {
            if (!Set(ref _chargeStart, Math.Round(value))) return;
            if (ChargeStop < _chargeStart + PowerSettings.MinChargeGap)
                ChargeStop = Math.Min(StopMax, _chargeStart + PowerSettings.MinChargeGap);
            Refresh();
        }
    }

    public double ChargeStop
    {
        get => _chargeStop;
        set
        {
            if (!Set(ref _chargeStop, Math.Round(value))) return;
            if (ChargeStart > _chargeStop - PowerSettings.MinChargeGap)
                ChargeStart = Math.Max(StartMin, _chargeStop - PowerSettings.MinChargeGap);
            Refresh();
        }
    }

    public bool IsCustomCharge => SelectedCharge == PowerSettings.CustomChargeMode && HasCustomThresholds;

    public string ActiveCharge =>
        _state is not { HasCharging: true } ? "—" : DescribeCharge(_state.ChargeMode!, _state.ChargeStart, _state.ChargeStop);

    public string ActiveThermal =>
        _state is not { HasThermal: true } ? "—" : PowerSettings.ThermalModeLabel(_state.ThermalMode!);

    public string ActiveWindowsPowerMode => WindowsPowerModeClient.Label(_windowsPowerMode);

    public string ActiveThermalSummary
    {
        get
        {
            if (!HasThermal) return _windowsPowerMode is not null ? ActiveWindowsPowerMode : "—";
            return _windowsPowerMode is not null ? $"{ActiveThermal} · {ActiveWindowsPowerMode}" : ActiveThermal;
        }
    }

    public string ThermalDescription
    {
        get
        {
            var baseDesc = ThermalOptions.FirstOrDefault(o => o.IsActive)?.Description ?? "";
            if (_windowsPowerMode is not { } win) return baseDesc;
            var suffix = _link
                ? $"Follows Windows: {WindowsPowerModeClient.Label(win)}. Choosing a profile switches to the Windows mode mapped to it."
                : $"Windows: {WindowsPowerModeClient.Label(win)}.";
            return baseDesc.Length > 0 ? $"{baseDesc} {suffix}" : suffix;
        }
    }

    public string FanRpmReadout
    {
        get
        {
            if (_fanState is not { IsSupported: true, Fans.Count: > 0 }) return "";
            var rpms = _fanState.Fans.Select(f => f.Rpm is { } r ? $"{r:N0}" : "—").ToArray();
            return $"{string.Join(" / ", rpms)} RPM";
        }
    }

    public string ActiveFanSummary => _fanState switch
    {
        null => "—",
        { IsSupported: false } => "Unavailable",
        _ => FanRpmReadout.Length > 0 ? $"{_fanSetting.Label} · {FanRpmReadout}" : _fanSetting.Label
    };

    public string FanDescription
    {
        get
        {
            var scope = _link && _windowsPowerMode is { } m ? $" in {WindowsPowerModeClient.Label(m)}" : "";
            var live = Automation.LiveTemp is { } t
                ? Automation.LiveRpm is { } rpm ? $" · EC CPU {t} °C → {rpm:N0} RPM" : $" · EC CPU {t} °C, BIOS in control below the curve"
                : "";
            return _fanSetting.Kind switch
            {
                FanSettingKind.Curve => $"{_fanSetting.Curve} curve{scope}{live}.",
                FanSettingKind.Fixed => $"Holds {_fanSetting.Rpm:N0} RPM{scope}. The BIOS takes over at {FanCurveEngine.CriticalC} °C or if the sensor fails.",
                _ => $"The BIOS controls fan speed{scope}. Edit curves in the Automation tab."
            };
        }
    }

    public string HostSummary => _actions.Policy.ServiceRunning ? "SERVICE" : "IN APP";

    public bool HasPendingCharge => PendingCharge.Length > 0;

    public string PendingCharge
    {
        get
        {
            if (_state is not { HasCharging: true } || SelectedCharge is not { } c) return "";
            var pending = DescribeCharge(c, HasCustomThresholds ? (int)ChargeStart : null, HasCustomThresholds ? (int)ChargeStop : null);
            return pending == ActiveCharge ? "" : "→ " + pending;
        }
    }

    string DescribeCharge(string mode, int? start, int? stop) =>
        mode == PowerSettings.CustomChargeMode && start is not null && stop is not null
            ? $"Custom {start}–{stop}%"
            : ChargeOptions.FirstOrDefault(o => o.Value == mode)?.Label ?? PowerSettings.ChargeModeLabel(mode);

    public string ApplyLabel => _isApplying ? "Writing…" : "Write to BIOS";

    public string SelectedChargeDescription => ChargeOptions.FirstOrDefault(o => o.IsSelected)?.Description ?? "";

    public bool HasChanges => _state is not null && !Equals(Pending(), EffectiveCurrent());
    public bool CanApply => HasChanges && CanEditCharging;
    public bool CanRefresh => !IsBusy && !_isSwitching;
    public bool IsWriting => _isApplying || _isSwitching;

    string? SelectedCharge => ChargeOptions.FirstOrDefault(o => o.IsSelected)?.Value;

    public Task LoadAsync() => RunAsync("Reading BIOS…", () =>
    {
        var power = _actions.Settings.Read();
        var fan = ReadFanSafely();
        var winMode = _actions.Windows.Read();
        return (power, fan, winMode);
    });

    public async Task SetThermalModeAsync(string mode)
    {
        if (!CanEditThermal || _state is null) return;
        await SwitchAsync($"Setting thermal profile to {PowerSettings.ThermalModeLabel(mode)}…", () => _actions.SetThermal(mode), rereadPower: true);
    }

    public async Task SetFanOptionAsync(string value)
    {
        if (!HasFans) return;
        _fanDebounce.Stop();
        FanSetting setting = value switch
        {
            FanAuto => FanSetting.Auto,
            FanFixed => FanSetting.ForRpm((int)_targetFanRpm),
            _ when value.StartsWith(FanCurvePrefix, StringComparison.Ordinal) => FanSetting.ForCurve(value[FanCurvePrefix.Length..]),
            _ => FanSetting.Auto
        };
        await SwitchAsync("Updating fan control…", () => _actions.SetFan(setting), rereadPower: false);
        ReadFanSetting();
        PopulateFanOptions();
        Refresh();
    }

    async void FanDebounce_Tick(object? sender, EventArgs e)
    {
        _fanDebounce.Stop();
        if (_disposed || _fanSetting.Kind != FanSettingKind.Fixed || !HasFans) return;
        if (_isSwitching) { _fanDebounce.Start(); return; }
        var target = (int)_targetFanRpm;
        if (target == _fanSetting.Rpm) return;
        await SwitchAsync($"Setting fans to {target:N0} RPM…", () => _actions.SetFan(FanSetting.ForRpm(target)), rereadPower: false);
        ReadFanSetting();
        Refresh();
    }

    void RunAction(Func<string> action, bool reread) =>
        App.RunGuarded(() => SwitchAsync("Saving…", action, reread));

    async Task SwitchAsync(string busyText, Func<string> action, bool rereadPower)
    {
        _isSwitching = true;
        Refresh();
        StatusIsError = false;
        Status = busyText;
        try
        {
            Status = await Task.Run(action);
            if (rereadPower) PopulateThermal(await Task.Run(_actions.Settings.Read));
            _windowsPowerMode = await Task.Run(_actions.Windows.Read);
        }
        catch (Exception e) when (e is BiosException or ArgumentException or UnauthorizedAccessException or Win32Exception
            or IOException or System.Security.SecurityException or InvalidOperationException or InvalidDataException)
        {
            StatusIsError = true;
            Status = e.Message;
            try { PopulateThermal(await Task.Run(_actions.Settings.Read)); }
            catch (Exception readErr) when (readErr is BiosException or ArgumentException) { }
        }
        finally
        {
            _isSwitching = false;
            ReadLink();
            Automation.Reload();
            Refresh();
        }
    }

    public async Task ApplyAsync()
    {
        if (_state is null || !HasChanges || IsBusy || AdminPasswordSet) return;
        var (state, change) = (_state, Pending());
        _isApplying = true;
        OnPropertyChanged(nameof(ApplyLabel));
        try
        {
            await RunAsync("Writing to BIOS…", () => (_actions.Settings.Apply(state, change), _fanState, _actions.Windows.Read()));
        }
        finally
        {
            _isApplying = false;
            OnPropertyChanged(nameof(ApplyLabel));
        }
    }

    public void PausePolling() { _pollPaused = true; _pollTimer.Stop(); }

    public void ResumePolling()
    {
        _pollPaused = false;
        if (_disposed || _pollTimer.IsEnabled) return;
        _pollTimer.Start();
        _ = PollSystemAsync();
    }

    public void Dispose()
    {
        _disposed = true;
        _pollTimer.Stop();
        _pollTimer.Tick -= PollTimer_Tick;
        _fanDebounce.Stop();
        _fanDebounce.Tick -= FanDebounce_Tick;
        Live.Dispose();
    }

    FanSnapshot ReadFanSafely()
    {
        try
        {
            _fanReader ??= new FanController(new DellFanClient());
            return _fanReader.Read();
        }
        catch (Exception e) when (e is BiosException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            return new FanSnapshot(false, FanMode.Auto, [], null, e.Message);
        }
    }

    async void PollTimer_Tick(object? sender, EventArgs e) => await PollSystemAsync();

    async Task PollSystemAsync()
    {
        if (_disposed || _pollPaused || _polling || IsBusy || _isSwitching) return;
        _polling = true;
        try
        {
            var readFans = _fanState?.IsSupported == true;
            var (snapshot, winMode) = await Task.Run(() => (readFans ? ReadFanSafely() : null, _actions.Windows.Read()));
            if (_disposed || IsBusy || _isSwitching) return;
            if (snapshot is not null) _fanState = snapshot;

            if (winMode != _windowsPowerMode)
            {
                _windowsPowerMode = winMode;
                // The policy host applies the mapped profile after its debounce; re-read the BIOS shortly after.
                if (_link) _thermalRecheck = 2;
                ReadFanSetting();
                PopulateFanOptions();
            }
            else if (_thermalRecheck > 0 && --_thermalRecheck == 0)
            {
                PopulateThermal(await Task.Run(_actions.Settings.Read));
            }

            Automation.UpdateLive();
            OnPropertyChanged(nameof(FanRpmReadout));
            OnPropertyChanged(nameof(ActiveFanSummary));
            OnPropertyChanged(nameof(FanDescription));
            OnPropertyChanged(nameof(ActiveWindowsPowerMode));
            OnPropertyChanged(nameof(ActiveThermalSummary));
            OnPropertyChanged(nameof(ThermalDescription));
            SyncLiveMetrics();
        }
        catch (Exception e) when (e is BiosException or UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // Keep controls usable if a transient read fails; the next tick retries.
        }
        finally
        {
            _polling = false;
        }
    }

    public void Revert() { if (_state is not null) Populate(_state); }

    public async Task RefreshOnActivationAsync()
    {
        if (IsBusy || _isSwitching) return;
        _actions.Policy.Reconcile();
        var pending = HasChanges ? Pending() : null;
        var previous = _state;
        await LoadAsync();
        if (pending is null || previous is null) return;
        if (pending.ChargeMode != previous.ChargeMode)
            foreach (var option in ChargeOptions) option.IsSelected = option.Value == pending.ChargeMode;
        if (HasCustomThresholds)
        {
            if (pending.ChargeStart is { } s && s != previous.ChargeStart) ChargeStart = s;
            if (pending.ChargeStop is { } e && e != previous.ChargeStop) ChargeStop = e;
        }
    }

    async Task RunAsync(string busyText, Func<(PowerState Power, FanSnapshot? Fan, WindowsPowerMode? WinPower)> work)
    {
        IsBusy = true;
        StatusIsError = false;
        Status = busyText;
        try
        {
            var (state, fan, winMode) = await Task.Run(work);
            _windowsPowerMode = winMode;
            Populate(state);
            if (fan is not null) _fanState = fan;
            ReadLink();
            ReadFanSetting();
            PopulateFanOptions();
            Automation.Load(state.AvailableThermalModes);
            Automation.UpdateLive();
            UpdatePollTimer();
            IsLoaded = true;
            Status = _isApplying ? $"Verified in BIOS · {ActiveCharge}" : $"Read at {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception e) when (e is BiosException or ArgumentException or FormatException or OverflowException
            or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            StatusIsError = true;
            Status = e.Message;
            // Firmware writes are not a transaction. Show what actually survived a partial failure.
            if (_isApplying)
            {
                try { Populate(await Task.Run(_actions.Settings.Read)); Status += " Current BIOS settings have been re-read."; }
                catch (Exception readError) when (readError is BiosException or ArgumentException or FormatException or OverflowException)
                { Status += " Some settings may have changed. Re-read before retrying."; }
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    void UpdatePollTimer()
    {
        if (!_disposed && !_pollPaused)
        {
            if (!_pollTimer.IsEnabled) _pollTimer.Start();
        }
        else
        {
            _pollTimer.Stop();
        }
    }

    void ReadLink()
    {
        _link = _actions.Policy.SafeRead().LinkWindowsPowerMode;
        OnPropertyChanged(nameof(LinkWindowsPowerMode));
    }

    void ReadFanSetting()
    {
        var config = _actions.Policy.SafeRead();
        _fanSetting = config.FanFor(_windowsPowerMode);
        if (_fanSetting is { Kind: FanSettingKind.Fixed, Rpm: { } rpm })
        {
            _targetFanRpm = rpm;
            OnPropertyChanged(nameof(TargetFanRpm));
            OnPropertyChanged(nameof(TargetFanRpmLabel));
        }
    }

    void PopulateFanOptions()
    {
        FanOptions.Clear();
        if (!HasFans) return;
        var config = _actions.Policy.SafeRead();
        FanOptions.Add(new OptionViewModel(new(FanAuto, "BIOS auto", "The BIOS manages fan speed."), _fanSetting.Kind == FanSettingKind.Auto, _ => { }));
        foreach (var curve in config.Curves)
            FanOptions.Add(new OptionViewModel(new(FanCurvePrefix + curve.Name, curve.Name, $"Follow the {curve.Name} curve."),
                _fanSetting.Kind == FanSettingKind.Curve && _fanSetting.Curve == curve.Name, _ => { }));
        FanOptions.Add(new OptionViewModel(new(FanFixed, "Fixed", $"Hold one speed ({FanMinRpm:N0}–{FanMaxRpm:N0} RPM)."),
            _fanSetting.Kind == FanSettingKind.Fixed, _ => { }));
    }

    void PopulateThermal(PowerState state)
    {
        _state = _state is null
            ? state
            : _state with { ThermalMode = state.ThermalMode, ThermalModes = state.AvailableThermalModes, AdminPasswordSet = state.AdminPasswordSet };

        ThermalOptions.Clear();
        foreach (var o in state.AvailableThermalModes)
            ThermalOptions.Add(new OptionViewModel(o, string.Equals(o.Value, state.ThermalMode, StringComparison.OrdinalIgnoreCase), _ => { }));
        Refresh();
    }

    void Populate(PowerState state)
    {
        _state = state;
        ChargeOptions.Clear();
        foreach (var o in state.ChargeModes)
            ChargeOptions.Add(new OptionViewModel(o, o.Value == state.ChargeMode, sel => Deselect(ChargeOptions, sel)));

        (StartMin, StartMax) = state.ChargeStartRange;
        (StopMin, StopMax) = state.ChargeStopRange;
        _chargeStart = state.ChargeStart ?? StartMin;
        _chargeStop = state.ChargeStop ?? StopMax;
        OnPropertyChanged(nameof(ChargeStart));
        OnPropertyChanged(nameof(ChargeStop));
        OnPropertyChanged(nameof(ActiveCharge));

        PopulateThermal(state);
    }

    // Radio buttons generated by an ItemsControl don't reliably clear each other, so do it here.
    void Deselect(ObservableCollection<OptionViewModel> options, OptionViewModel selected)
    {
        foreach (var o in options)
            if (o != selected && o.IsSelected) o.IsSelected = false;
        Refresh();
    }

    PowerChange Pending() => new(
        SelectedCharge ?? _state!.ChargeMode,
        HasCustomThresholds ? (int)ChargeStart : _state!.ChargeStart,
        HasCustomThresholds ? (int)ChargeStop : _state!.ChargeStop);

    // Thresholds only matter in Custom mode, so ignore them when comparing otherwise.
    PowerChange EffectiveCurrent()
    {
        var current = _state!.ToChange();
        return SelectedCharge == PowerSettings.CustomChargeMode && HasCustomThresholds
            ? current
            : current with
            {
                ChargeStart = HasCustomThresholds ? (int)ChargeStart : current.ChargeStart,
                ChargeStop = HasCustomThresholds ? (int)ChargeStop : current.ChargeStop
            };
    }

    void SyncLiveMetrics() => Live.UpdateSystemContext(
        FanRpmReadout.Length > 0 ? FanRpmReadout : ActiveFanSummary,
        ActiveThermal,
        ActiveWindowsPowerMode,
        _link,
        Automation.LoopText,
        Automation.LoopCost);

    void Refresh()
    {
        OnPropertyChanged(nameof(AdminPasswordSet));
        OnPropertyChanged(nameof(HasCharging));
        OnPropertyChanged(nameof(HasCustomThresholds));
        OnPropertyChanged(nameof(ChargingMissing));
        OnPropertyChanged(nameof(HasThermal));
        OnPropertyChanged(nameof(ThermalMissing));
        OnPropertyChanged(nameof(ActiveThermal));
        OnPropertyChanged(nameof(ActiveWindowsPowerMode));
        OnPropertyChanged(nameof(ActiveThermalSummary));
        OnPropertyChanged(nameof(ThermalDescription));
        OnPropertyChanged(nameof(CanEditThermal));
        OnPropertyChanged(nameof(CanLinkWindowsPower));
        OnPropertyChanged(nameof(LinkWindowsPowerMode));
        OnPropertyChanged(nameof(HasFans));
        OnPropertyChanged(nameof(FansMissing));
        OnPropertyChanged(nameof(FansMissingNote));
        OnPropertyChanged(nameof(IsFixedFan));
        OnPropertyChanged(nameof(TargetFanRpmLabel));
        OnPropertyChanged(nameof(FanRpmReadout));
        OnPropertyChanged(nameof(ActiveFanSummary));
        OnPropertyChanged(nameof(FanDescription));
        OnPropertyChanged(nameof(IsCustomCharge));
        OnPropertyChanged(nameof(SelectedChargeDescription));
        OnPropertyChanged(nameof(PendingCharge));
        OnPropertyChanged(nameof(HasPendingCharge));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(CanApply));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanEditCharging));
        OnPropertyChanged(nameof(CanEditFans));
        OnPropertyChanged(nameof(HostSummary));
        SyncLiveMetrics();
    }
}
