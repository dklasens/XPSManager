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

    /// <summary>Screen readers get the "active" marker the accent square shows visually.</summary>
    public string AutomationStatus => IsActive ? "Active" : "";

    /// <summary>What the user has picked in the UI.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set { if (Set(ref _isSelected, value) && value) onSelected(this); }
    }
}

/// <summary>
/// Home (and the tray flyout) plus the readout band. One commit rule: a choice writes when it is picked, and its
/// section reports Writing… then Verified in BIOS. Only custom charge limits wait for an explicit Apply, so a slider
/// drag never becomes a burst of firmware writes.
/// </summary>
public sealed class MainViewModel : Observable, IDisposable
{
    public const string FanAuto = "auto", FanCurveOption = "curve", FanFixed = "fixed";

    readonly DispatcherTimer _fanDebounce = new() { Interval = TimeSpan.FromMilliseconds(400) };
    readonly QuickActions _actions;
    PowerState? _state;
    readonly bool _quick;
    bool _cached;
    HardwareReadings? _shownReadings;
    Guid _shownEdit;
    FanSnapshot? _fanState;
    FanSetting _fanSetting = FanSetting.Auto;
    double _targetFanRpm = FanController.DefaultTargetRpm;
    string? _selectedCurve;
    WindowsPowerMode? _windowsPowerMode;
    bool _link;
    bool _isBusy;
    bool _isApplying;
    bool _isSwitching;
    bool _isLoaded;
    bool _polling;
    bool _pollPaused;
    bool _disposed;
    bool _populatingFans;
    int _thermalRecheck;
    (string Title, string Message)? _error;
    double _chargeStart, _chargeStop;
    int _startMin, _startMax = 100, _stopMin, _stopMax = 100;

    public MainViewModel(QuickActions actions, UpdateCoordinator updates, bool quick = false)
    {
        _actions = actions;
        Updates = updates;
        _quick = quick;
        if (!quick)
        {
            Automation = new AutomationViewModel(actions);
            AppTab = new AppTabViewModel(actions, updates, Live, Device);
            Automation.Changed += () => { ReadLink(); ReadFanSetting(); PopulateFanOptions(); Refresh(); };
            AppTab.FanPermissionChanged += () => { _actions.Policy.Reconcile(); Automation.Reload(); PopulateFanOptions(); Refresh(); };
            Automation.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(AutomationViewModel.StatusIsError) or nameof(AutomationViewModel.Status)) ForwardError(Automation.StatusIsError, "Error · Automation not saved.", Automation.Status); };
            AppTab.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(AppTabViewModel.StatusIsError) or nameof(AppTabViewModel.Status)) ForwardError(AppTab.StatusIsError, "Error · Setting not changed.", AppTab.Status); };
            Updates.PropertyChanged += OnUpdatesChanged;
            App.RunGuarded(LoadIdentityAsync);
        }
        _actions.Policy.Changed += OnPolicyChanged;
        Live.SystemSample += OnSystemSample;
        _fanDebounce.Tick += FanDebounce_Tick;
        ChargeState.Show("Reading…");
        ShowAutomation = new RelayCommand(() => ShowAutomationRequested?.Invoke());
        if (actions.Hardware.Last is { } sample)
        {
            _cached = true;
            _windowsPowerMode = sample.Windows.Effective;
            _fanState = sample.Fans;
            Populate(sample.Power);
            ReadLink();
            ReadFanSetting();
            PopulateFanOptions();
            _shownReadings = sample;
            ChargeState.Show("Last reading · refreshing");
        }
    }

    async Task LoadIdentityAsync()
    {
        var (device, optimizer) = await _actions.Identity.Value;
        if (_disposed) return;
        Device = device;
        OnPropertyChanged(nameof(Device));
        AppTab?.SetDevice(device);
        if (Automation is not null) Automation.OptimizerInstalled = optimizer;
        Automation?.RefreshHost();
        RebuildNotices();
    }

    // App-wide sources outlive this view model (the tray panel makes one per opening), so these are unsubscribed in Dispose.
    void OnUpdatesChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(UpdateCoordinator.HasUpdate) or nameof(UpdateCoordinator.CanInstall) or nameof(UpdateCoordinator.UpdateTitle))
            RebuildNotices();
    }

    void OnPolicyChanged()
    {
        if (_disposed) return;
        if (HasFans != (FanOptions.Count > 0))
        {
            ReadFanSetting();
            PopulateFanOptions();
            Refresh();
        }
        Automation?.RefreshHost();
        AppTab?.RefreshHost();
        OnPropertyChanged(nameof(HostSummary));
        OnPropertyChanged(nameof(HostIsService));
        OnPropertyChanged(nameof(HostDetail));
    }

    public AutomationViewModel? Automation { get; }
    public AppTabViewModel? AppTab { get; }
    public UpdateCoordinator Updates { get; }

    /// <summary>Raised when the Install action of the update notice is chosen; the window runs the install.</summary>
    public event Action? InstallRequested;

    /// <summary>Raised by "Change in Automation" and "Edit curves".</summary>
    public event Action? ShowAutomationRequested;

    public RelayCommand ShowAutomation { get; }

    // ---- Section state and notices

    public SectionState ChargeState { get; } = new();
    public SectionState ThermalState { get; } = new();
    public SectionState FanState { get; } = new();

    /// <summary>The InfoBars under the tabs: at most one per severity, errors first.</summary>
    public ObservableCollection<Notice> Notices { get; } = [];

    void ForwardError(bool isError, string title, string message)
    {
        if (!isError)
        {
            if (_error?.Title == title) ClearError();
            return;
        }
        _error = (title, message);
        RebuildNotices();
    }

    void RebuildNotices()
    {
        Notices.Clear();
        if (_error is { } e)
            Notices.Add(new Notice(InfoSeverity.Error, e.Title, e.Message,
                SecondaryText: "Dismiss", Secondary: new RelayCommand(() => { _error = null; RebuildNotices(); })));
        if (AdminPasswordSet)
            Notices.Add(new Notice(InfoSeverity.Warning, "Warning · A BIOS administrator password is set.",
                "Charging and thermal settings are read-only until the password is cleared in BIOS setup."));
        else if (Automation?.OptimizerInstalled == true && _link)
            Notices.Add(new Notice(InfoSeverity.Warning, "Warning · Dell Optimizer is installed.",
                "Turn off its “Synchronize thermal management mode with Windows power mode” option, or the two apps will keep overriding each other."));
        if (Updates.HasUpdate)
            Notices.Add(new Notice(InfoSeverity.Info, $"Update · {Updates.UpdateTitle}.", "Checksum verified before it installs.",
                PrimaryText: "Install", Primary: new RelayCommand(() => InstallRequested?.Invoke(), () => Updates.CanInstall),
                SecondaryText: "Later", Secondary: new RelayCommand(Updates.Skip)));
        OnPropertyChanged(nameof(HasNotices));
    }

    public bool HasNotices => Notices.Count > 0;

    void ReportError(string title, string message)
    {
        _error = (title, message);
        RebuildNotices();
    }

    void ClearError()
    {
        if (_error is null) return;
        _error = null;
        RebuildNotices();
    }

    // ---- Readout band

    public DeviceInfo Device { get; private set; } = new("XPS", "—");

    /// <summary>Live readings for the readout band and Monitor.</summary>
    public TelemetryViewModel Live { get; } = (System.Windows.Application.Current as App)?.Telemetry ?? new();

    public bool HostIsService => _actions.Policy.ServiceRunning;
    public string HostSummary => HostIsService ? "SERVICE ON" : "IN APP";
    public string HostDetail => HostIsService
        ? "Automation runs in the XPS Manager background service."
        : "Automation runs in this app while it is open or in the notification area.";

    public string ActiveCharge =>
        _state is not { HasCharging: true } ? "—" : DescribeCharge(_state.ChargeMode!, _state.ChargeStart, _state.ChargeStop);

    public string ActiveThermal =>
        _state is not { HasThermal: true } ? "—" : PowerSettings.ThermalModeLabel(_state.ThermalMode!);

    public string ActiveWindowsPowerMode => WindowsPowerModeClient.Label(_windowsPowerMode);

    public string ActiveThermalSummary => !HasThermal ? (_windowsPowerMode is not null ? ActiveWindowsPowerMode : "—")
        : IsFollowingWindows ? $"{ActiveThermal} · following Windows" : ActiveThermal;

    public string FanRpmReadout
    {
        get
        {
            if (_fanState is not { IsSupported: true, Fans.Count: > 0 }) return "";
            var rpms = _fanState.Fans.Select(f => f.Rpm is { } r ? $"{r:N0}" : "—").ToArray();
            return $"{string.Join(" · ", rpms)} RPM";
        }
    }

    public string ActiveFanProfile => _fanState switch
    {
        null => "—",
        { IsSupported: false } => "Unavailable",
        _ => FanLabel(_fanSetting)
    };
    public string ActiveFanSummary => FanRpmReadout is { Length: > 0 } rpm ? $"{ActiveFanProfile} · {rpm}" : ActiveFanProfile;

    static string FanLabel(FanSetting s) => s.Kind switch
    {
        FanSettingKind.Curve => $"Curve “{s.Curve}”",
        FanSettingKind.Fixed => s.Label,
        _ => "Auto"
    };

    // ---- Capability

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
    public bool IsCurveFan => HasFans && _fanSetting.Kind == FanSettingKind.Curve;
    public int FanMinRpm => FanController.MinTargetRpm;
    public int FanMaxRpm => FanController.MaxTargetRpm;
    public int FanRpmStep => FanController.TargetRpmStep;

    public bool CanEditCharging => !_cached && !IsBusy && !_isSwitching && HasCharging && !AdminPasswordSet;
    public bool CanEditThermal => !_cached && !IsBusy && !_isSwitching && HasThermal && !AdminPasswordSet;
    public bool CanEditFans => !_cached && !IsBusy && !_isSwitching && HasFans;
    public bool IsLoadingEmpty => IsBusy && _state is null;

    /// <summary>The Windows power mode decides the thermal profile; Home shows a line instead of the choices.</summary>
    public bool IsFollowingWindows => _link && _windowsPowerMode is not null;
    public bool ShowThermalChoices => HasThermal && !IsFollowingWindows;
    public bool ShowThermalFollowing => HasThermal && IsFollowingWindows;
    public string ThermalFollowingText => $"Following Windows · {ActiveWindowsPowerMode} → {ActiveThermal}.";

    public bool LinkWindowsPowerMode => _link;

    // ---- Charging

    public ObservableCollection<OptionViewModel> ChargeOptions { get; } = [];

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
            RefreshCharge();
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
            RefreshCharge();
        }
    }

    public bool IsCustomCharge => SelectedCharge == PowerSettings.CustomChargeMode && HasCustomThresholds;
    public string SelectedChargeDescription => ChargeOptions.FirstOrDefault(o => o.IsSelected)?.Description ?? "";
    public bool HasChanges => _state is not null && !Equals(Pending(), EffectiveCurrent());
    public bool CanApplyCustom => IsCustomCharge && HasChanges && CanEditCharging;
    public string ApplyCustomLabel => _isApplying ? "Writing…" : $"Apply {(int)ChargeStart}–{(int)ChargeStop}%";
    public bool CanRefresh => !IsBusy && !_isSwitching;
    public bool IsWriting => _isApplying || _isSwitching || Automation?.CanEdit == false ||
        AppTab is { SavingPermission: true } or { SavingStartup: true };

    string? SelectedCharge => ChargeOptions.FirstOrDefault(o => o.IsSelected)?.Value;

    string DescribeCharge(string mode, int? start, int? stop) =>
        mode == PowerSettings.CustomChargeMode && start is not null && stop is not null
            ? $"Custom {start}–{stop}%"
            : ChargeOptions.FirstOrDefault(o => o.Value == mode)?.Label ?? PowerSettings.ChargeModeLabel(mode);

    void OnChargePicked(OptionViewModel picked)
    {
        Deselect(ChargeOptions, picked);
        if (picked.Value != PowerSettings.CustomChargeMode || !HasCustomThresholds)
            App.RunGuarded(WriteChargeAsync);
    }

    /// <summary>Writes the selected charge mode (and, for Custom, its limits) and verifies it.</summary>
    public async Task WriteChargeAsync()
    {
        if (_state is null || !HasChanges || !CanEditCharging) return;
        var (state, change) = (_state, Pending());
        _isApplying = true;
        ChargeState.Busy();
        RefreshCharge();
        try
        {
            if (await RunAsync(() => _actions.Hardware.ExecuteAsync(() =>
                (_actions.Settings.Apply(state, change), _fanState, _actions.Windows.Read())), "Error · Charging not changed."))
                ChargeState.Verified();
            else
                ChargeState.Failed();
        }
        finally
        {
            _isApplying = false;
            RefreshCharge();
        }
    }

    void RefreshCharge()
    {
        OnPropertyChanged(nameof(IsCustomCharge));
        OnPropertyChanged(nameof(SelectedChargeDescription));
        OnPropertyChanged(nameof(HasChanges));
        OnPropertyChanged(nameof(CanApplyCustom));
        OnPropertyChanged(nameof(ApplyCustomLabel));
        OnPropertyChanged(nameof(CanEditCharging));
        if (!_isApplying && IsCustomCharge && HasChanges) ChargeState.Pending("Not applied yet");
        else if (!_isApplying && ChargeState.Kind == SectionStateKind.Pending) ChargeState.Clear(); // backed out: nothing was written
    }

    // ---- Thermal

    public ObservableCollection<OptionViewModel> ThermalOptions { get; } = [];

    public string ThermalDescription => ThermalOptions.FirstOrDefault(o => o.IsActive)?.Description ?? "";

    public async Task SetThermalModeAsync(string mode)
    {
        if (!CanEditThermal || _state is null) return;
        if (string.Equals(mode, _state.ThermalMode, StringComparison.OrdinalIgnoreCase)) return;
        ThermalState.Busy();
        var ok = await SwitchAsync(() => _actions.SetThermal(mode), rereadPower: true, "Error · Thermal profile not changed.");
        if (ok) ThermalState.Verified(); else ThermalState.Failed();
    }

    // ---- Fans

    public ObservableCollection<OptionViewModel> FanOptions { get; } = [];
    public ObservableCollection<string> CurveNames { get; } = [];

    /// <summary>The curve the Curve option uses. Changing it while a curve runs applies the new one.</summary>
    public string? SelectedCurve
    {
        get => _selectedCurve;
        set
        {
            // While the list is rebuilt the picker pushes null; ignore it so the last curve used is remembered.
            if (_populatingFans || value is null || !Set(ref _selectedCurve, value)) return;
            if (_fanSetting.Kind == FanSettingKind.Curve && _fanSetting.Curve != value)
                App.RunGuarded(() => ApplyFanAsync(FanSetting.ForCurve(value)));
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

    public string FanDescription
    {
        get
        {
            var scope = IsFollowingWindows && _windowsPowerMode is { } m ? $" Saved for {WindowsPowerModeClient.Label(m)}." : "";
            return _fanSetting.Kind switch
            {
                FanSettingKind.Curve => $"Follows the curve from the EC CPU temperature. Below the first point the BIOS takes over; at {FanCurveEngine.CriticalC} °C the fans run at full speed.{scope}",
                FanSettingKind.Fixed => $"Holds one speed. At {FanCurveEngine.CriticalC} °C the fans run at full speed; the BIOS takes over if the sensor fails.{scope}",
                _ => $"The BIOS controls the fans for the thermal profile.{scope}"
            };
        }
    }

    public Task SetFanOptionAsync(string value)
    {
        if (!CanEditFans) return Task.CompletedTask;
        _fanDebounce.Stop();
        var curve = _selectedCurve ?? CurveNames.FirstOrDefault();
        FanSetting setting = value switch
        {
            FanFixed => FanSetting.ForRpm((int)_targetFanRpm),
            FanCurveOption when curve is not null => FanSetting.ForCurve(curve),
            _ => FanSetting.Auto
        };
        return setting == _fanSetting ? Task.CompletedTask : ApplyFanAsync(setting);
    }

    int _fanRequest;
    CancellationTokenSource? _confirmation;

    async Task ApplyFanAsync(FanSetting setting)
    {
        var request = ++_fanRequest;
        _confirmation?.Cancel();
        FanState.Busy("Applying…");
        var asked = DateTimeOffset.Now;
        FanEdit? edit = null;
        var ok = await SwitchAsync(() => (edit = _actions.SetFan(setting)).Label, rereadPower: false, "Error · Fans not changed.");
        if (_disposed || request != _fanRequest) return;
        ReadFanSetting();
        PopulateFanOptions();
        Refresh();
        if (!ok || edit is null) { FanState.Failed(); return; }

        // Saving is not applying: wait for the host (service or this app) to report the firmware result.
        FanState.Busy(_actions.Policy.ServiceRunning ? "Saved · waiting for the service…" : "Saved · applying…");
        using var confirmation = _confirmation = new CancellationTokenSource();
        PolicyStatus? status;
        bool superseded;
        try
        {
            (status, superseded) = await _actions.Policy.WaitForAppliedAsync(edit.Saved, asked,
                TimeSpan.FromSeconds(8), confirmation.Token);
        }
        catch (OperationCanceledException) when (confirmation.IsCancellationRequested) { return; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidDataException)
        {
            if (!_disposed && request == _fanRequest)
            {
                FanState.Pending("Saved · confirmation unavailable");
                ReportError("Fan control", e.Message);
            }
            return;
        }
        finally { if (_confirmation == confirmation) _confirmation = null; }
        if (_disposed || request != _fanRequest) return;
        if (superseded || _actions.Policy.SafeRead().EditId != edit.Saved.EditId) { FanState.Clear(); return; }
        switch (edit.Result(status))
        {
            case FanApplyResult.Applied: FanState.Verified("Applied"); break;
            case FanApplyResult.InactiveMode: FanState.Show("Saved for " + WindowsPowerModeClient.Label(edit.Scope)); break;
            case FanApplyResult.DeferredToBios: FanState.Show("Saved · BIOS in control"); break;
            case FanApplyResult.CriticalOverride: FanState.Show("Saved · full speed for safety"); break;
            case FanApplyResult.Unavailable: FanState.Failed("Fan control unavailable"); break;
            case FanApplyResult.Failed:
                FanState.Failed("Could not apply");
                ReportError("Fan control", status?.FanError ?? "Check the fan control status in Automation.");
                break;
            default: FanState.Pending("Saved · awaiting confirmation"); break;
        }
    }

    async void FanDebounce_Tick(object? sender, EventArgs e)
    {
        _fanDebounce.Stop();
        if (_disposed || _cached || _fanSetting.Kind != FanSettingKind.Fixed || !HasFans) return;
        if (_isSwitching || IsBusy) { _fanDebounce.Start(); return; }
        var target = (int)_targetFanRpm;
        if (target == _fanSetting.Rpm) return;
        await ApplyFanAsync(FanSetting.ForRpm(target));
    }

    // ---- Loading and writing

    public bool IsBusy { get => _isBusy; private set { if (Set(ref _isBusy, value)) Refresh(); } }
    public bool IsLoaded { get => _isLoaded; private set => Set(ref _isLoaded, value); }

    public Task LoadAsync() => LoadAsync(false);

    async Task LoadAsync(bool force)
    {
        HardwareReadings? loaded = null;
        if (await RunAsync(async () =>
            {
                var sample = await _actions.Hardware.RefreshAsync(force);
                while (!_disposed && !ReferenceEquals(sample, _actions.Hardware.Last))
                    sample = await _actions.Hardware.RefreshAsync();
                loaded = sample;
                return (sample.Power, sample.Fans, sample.Windows.Effective);
            }, "Error · Could not read the BIOS."))
        {
            _shownReadings = loaded;
            if (IsCustomCharge && HasChanges) ChargeState.Pending("Not applied yet");
            else ChargeState.Show($"Read at {DateTime.Now:HH:mm}");
            ThermalState.Show(IsFollowingWindows ? "Windows decides" : $"Read at {DateTime.Now:HH:mm}");
            FanState.Clear();
        }
        else if (!_disposed)
        {
            ChargeState.Failed(_cached ? "Previous reading" : "Read failed");
            ThermalState.Clear();
            FanState.Clear();
        }
    }

    async Task<bool> SwitchAsync(Func<string> action, bool rereadPower, string errorTitle)
    {
        _isSwitching = true;
        Refresh();
        var ok = true;
        try
        {
            await _actions.Hardware.ExecuteAsync(action);
            if (_disposed) return true;
            if (rereadPower)
            {
                var state = await _actions.Hardware.ReadPowerAsync();
                if (_disposed) return true;
                PopulateThermal(state);
            }
            _windowsPowerMode = await Task.Run(_actions.Windows.Read);
            ClearError();
        }
        catch (Exception e) when (e is BiosException or ArgumentException or UnauthorizedAccessException or Win32Exception
            or IOException or System.Security.SecurityException or InvalidOperationException or InvalidDataException)
        {
            ok = false;
            ReportError(errorTitle, e.Message);
            try
            {
                if (!_disposed && rereadPower)
                {
                    var current = await _actions.Hardware.ReadPowerAsync();
                    if (!_disposed) PopulateThermal(current);
                }
            }
            catch (Exception readErr) when (readErr is BiosException or ArgumentException or UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        }
        finally
        {
            _isSwitching = false;
            if (!_disposed)
            {
                ReadLink();
                Automation?.Reload();
                Refresh();
            }
        }
        return ok;
    }

    async Task<bool> RunAsync(Func<Task<(PowerState Power, FanSnapshot? Fan, WindowsPowerMode? WinPower)>> work, string errorTitle)
    {
        IsBusy = true;
        try
        {
            var (state, fan, winMode) = await work();
            if (_disposed) return false;
            _cached = false;
            _windowsPowerMode = winMode;
            if (!ReferenceEquals(_shownReadings?.Power, state)) Populate(state, preserveDraft: !_isApplying);
            if (fan is not null) _fanState = fan;
            ReadLink();
            ReadFanSetting();
            PopulateFanOptions();
            Automation?.Load(state.AvailableThermalModes);
            Automation?.UpdateLive();
            IsLoaded = true;
            ClearError();
            RebuildNotices();
            return true;
        }
        catch (Exception e) when (e is BiosException or ArgumentException or FormatException or OverflowException
            or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            if (_disposed) return false;
            if (!_isApplying) _cached = _state is not null;
            var message = e.Message;
            // Firmware writes are not a transaction. Show what actually survived a partial failure.
            if (_isApplying)
            {
                try
                {
                    var current = await _actions.Hardware.ReadPowerAsync();
                    if (_disposed) return false;
                    Populate(current);
                    message += " Current BIOS settings have been re-read.";
                }
                catch (Exception readError) when (readError is BiosException or ArgumentException or FormatException or OverflowException
                    or IOException or UnauthorizedAccessException or System.Security.SecurityException)
                { message += " Some settings may have changed. Re-read (F5) before retrying."; }
            }
            ReportError(errorTitle, message);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal bool NeedsFanRead => !_quick && IsLoaded && !_disposed && !_pollPaused && !IsBusy && !_isSwitching && _fanState?.IsSupported == true;

    public void PausePolling() => _pollPaused = true;

    public void ResumePolling()
    {
        _pollPaused = false;
        if (!_disposed) App.RunGuarded(Live.PollSystemAsync);
    }

    public void Dispose()
    {
        _disposed = true;
        _confirmation?.Cancel();
        Updates.PropertyChanged -= OnUpdatesChanged;
        _actions.Policy.Changed -= OnPolicyChanged;
        Live.SystemSample -= OnSystemSample;
        _fanDebounce.Stop();
        _fanDebounce.Tick -= FanDebounce_Tick;
        if (System.Windows.Application.Current is not App) Live.Dispose(); // The app's shared sampler outlives its views.
    }

    void OnSystemSample(WindowsPowerState windows, FanSnapshot? fans)
    {
        if (!_disposed && IsLoaded) App.RunGuarded(() => ApplySampleAsync(windows, _quick ? null : fans));
    }

    async Task ApplySampleAsync(WindowsPowerState windows, FanSnapshot? snapshot)
    {
        if (_disposed || _pollPaused || _polling || IsBusy || _isSwitching) return;
        _polling = true;
        try
        {
            var winMode = windows.Effective;
            if (snapshot is not null)
            {
                _fanState = snapshot;
                if (!snapshot.IsSupported)
                {
                    PopulateFanOptions();
                    Refresh();
                }
            }

            if (winMode != _windowsPowerMode)
            {
                _windowsPowerMode = winMode;
                // The policy host applies the mapped profile after its debounce; re-read the BIOS shortly after.
                if (_link) _thermalRecheck = 2;
                ReadFanSetting();
                PopulateFanOptions();
                Refresh();
            }
            else if (_thermalRecheck > 0 && --_thermalRecheck == 0)
            {
                var thermal = await _actions.Hardware.ReadPowerAsync();
                if (_disposed || _pollPaused || IsBusy || _isSwitching) return;
                PopulateThermal(thermal);
            }

            Automation?.UpdateLive(windows);
            OnPropertyChanged(nameof(FanRpmReadout));
            OnPropertyChanged(nameof(ActiveFanSummary));
            OnPropertyChanged(nameof(ActiveWindowsPowerMode));
            OnPropertyChanged(nameof(ActiveThermalSummary));
            OnPropertyChanged(nameof(ThermalFollowingText));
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

    public async Task RefreshOnActivationAsync()
    {
        if (_disposed || IsBusy || IsWriting) return;
        _actions.Policy.Reconcile();
        var modeChanged = _windowsPowerMode != _actions.Windows.Read();
        if (!_cached && !modeChanged && _shownReadings is { Fresh: true } shown &&
            ReferenceEquals(shown, _actions.Hardware.Last) && _shownEdit == _actions.Policy.SafeRead().EditId)
            return;
        await LoadAsync(force: modeChanged || _cached);
    }

    void ReadLink()
    {
        _link = _actions.Policy.SafeRead().LinkWindowsPowerMode;
        OnPropertyChanged(nameof(LinkWindowsPowerMode));
        if (IsFollowingWindows) ThermalState.Show("Windows decides");
        else if (ThermalState.Text == "Windows decides") ThermalState.Clear();
        RebuildNotices();
    }

    void ReadFanSetting()
    {
        var config = _actions.Policy.SafeRead();
        _shownEdit = config.EditId;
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
        _populatingFans = true;
        try
        {
            FanOptions.Clear();
            var config = _actions.Policy.SafeRead();
            CurveNames.Clear();
            foreach (var curve in config.Curves) CurveNames.Add(curve.Name);
            _selectedCurve = _fanSetting.Kind == FanSettingKind.Curve && CurveNames.Contains(_fanSetting.Curve ?? "")
                ? _fanSetting.Curve
                : CurveNames.Contains(_selectedCurve ?? "") ? _selectedCurve : CurveNames.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedCurve));
            if (!HasFans) return;
            FanOptions.Add(new OptionViewModel(new(FanAuto, "Auto", "The BIOS controls the fans."), _fanSetting.Kind == FanSettingKind.Auto, _ => { }));
            if (CurveNames.Count > 0)
                FanOptions.Add(new OptionViewModel(new(FanCurveOption, "Curve", "Follow one of your fan curves."), _fanSetting.Kind == FanSettingKind.Curve, _ => { }));
            FanOptions.Add(new OptionViewModel(new(FanFixed, "Fixed", $"Hold one speed ({FanMinRpm:N0}–{FanMaxRpm:N0} RPM)."),
                _fanSetting.Kind == FanSettingKind.Fixed, _ => { }));
        }
        finally { _populatingFans = false; }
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

    void Populate(PowerState state, bool preserveDraft = true)
    {
        // Only Custom has an explicit Apply. Never replay an immediate choice during a refresh.
        var previous = _state;
        var draft = preserveDraft && IsCustomCharge && HasChanges ? Pending() : null;
        _state = state;
        ChargeOptions.Clear();
        foreach (var o in state.ChargeModes)
            ChargeOptions.Add(new OptionViewModel(o, o.Value == state.ChargeMode, OnChargePicked));

        (StartMin, StartMax) = state.ChargeStartRange;
        (StopMin, StopMax) = state.ChargeStopRange;
        _chargeStart = state.ChargeStart ?? StartMin;
        _chargeStop = state.ChargeStop ?? StopMax;
        OnPropertyChanged(nameof(ChargeStart));
        OnPropertyChanged(nameof(ChargeStop));
        OnPropertyChanged(nameof(ActiveCharge));

        PopulateThermal(state);
        if (draft is null || previous is null || !state.HasCustomThresholds ||
            ChargeOptions.FirstOrDefault(o => o.Value == PowerSettings.CustomChargeMode) is not { } custom) return;
        custom.IsSelected = true;
        // Preserve only edited fields, merging untouched values from the new firmware read.
        if (draft.ChargeStart is { } start && start != previous.ChargeStart)
            ChargeStart = Math.Clamp(start, StartMin, StartMax);
        if (draft.ChargeStop is { } stop && stop != previous.ChargeStop)
            ChargeStop = Math.Clamp(stop, StopMin, StopMax);
        RefreshCharge();
    }

    // Radio buttons generated by an ItemsControl don't reliably clear each other, so do it here.
    void Deselect(ObservableCollection<OptionViewModel> options, OptionViewModel selected)
    {
        foreach (var o in options)
            if (o != selected && o.IsSelected) o.IsSelected = false;
        RefreshCharge();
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

    void SyncLiveMetrics()
    {
        if (_disposed || Automation is null) return;
        Live.UpdateSystemContext(FanRpmReadout.Length > 0 ? FanRpmReadout : ActiveFanSummary,
            ActiveThermal, ActiveWindowsPowerMode, _link, Automation.LoopText, Automation.LoopCost);
    }

    void Refresh()
    {
        if (_disposed) return;
        OnPropertyChanged(nameof(IsLoadingEmpty));
        OnPropertyChanged(nameof(AdminPasswordSet));
        OnPropertyChanged(nameof(HasCharging));
        OnPropertyChanged(nameof(HasCustomThresholds));
        OnPropertyChanged(nameof(ChargingMissing));
        OnPropertyChanged(nameof(HasThermal));
        OnPropertyChanged(nameof(ThermalMissing));
        OnPropertyChanged(nameof(ActiveCharge));
        OnPropertyChanged(nameof(ActiveThermal));
        OnPropertyChanged(nameof(ActiveWindowsPowerMode));
        OnPropertyChanged(nameof(ActiveThermalSummary));
        OnPropertyChanged(nameof(ThermalDescription));
        OnPropertyChanged(nameof(ThermalFollowingText));
        OnPropertyChanged(nameof(IsFollowingWindows));
        OnPropertyChanged(nameof(ShowThermalChoices));
        OnPropertyChanged(nameof(ShowThermalFollowing));
        OnPropertyChanged(nameof(CanEditThermal));
        OnPropertyChanged(nameof(LinkWindowsPowerMode));
        OnPropertyChanged(nameof(HasFans));
        OnPropertyChanged(nameof(FansMissing));
        OnPropertyChanged(nameof(FansMissingNote));
        OnPropertyChanged(nameof(IsFixedFan));
        OnPropertyChanged(nameof(IsCurveFan));
        OnPropertyChanged(nameof(TargetFanRpmLabel));
        OnPropertyChanged(nameof(FanRpmReadout));
        OnPropertyChanged(nameof(ActiveFanSummary));
        OnPropertyChanged(nameof(FanDescription));
        OnPropertyChanged(nameof(ActiveFanProfile));
        OnPropertyChanged(nameof(CanRefresh));
        OnPropertyChanged(nameof(CanEditFans));
        OnPropertyChanged(nameof(HostSummary));
        OnPropertyChanged(nameof(HostIsService));
        OnPropertyChanged(nameof(HostDetail));
        RefreshCharge();
        SyncLiveMetrics();
    }
}
