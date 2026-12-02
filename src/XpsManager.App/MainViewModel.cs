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

    /// <summary>What the BIOS currently has set.</summary>
    public bool IsActive { get; } = isActive;

    /// <summary>Screen readers get the "active" marker the cobalt square shows visually.</summary>
    public string AutomationStatus => IsActive ? "Active in BIOS" : "";

    /// <summary>What the user has picked in the UI.</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set { if (Set(ref _isSelected, value) && value) onSelected(this); }
    }
}

public sealed class MainViewModel : Observable, IDisposable
{
    readonly DispatcherTimer _pollTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer _fanDebounce = new() { Interval = TimeSpan.FromMilliseconds(200) };
    readonly IWindowsPowerModeClient _winPower;
    PowerSettings? _settings;
    PowerState? _state;
    FanController? _fanController;
    FanSnapshot? _fanState;
    FanMode _fanMode = FanMode.Auto;
    double _targetFanRpm = FanController.DefaultTargetRpm;
    int? _pendingCustomRpm;
    WindowsPowerMode? _windowsPowerMode;
    bool _linkWindowsPowerMode;
    string _preferredEfficiencyThermal = "Quiet";
    bool _isBusy;
    bool _isApplying;
    bool _isSwitchingFan;
    bool _isSwitchingThermal;
    bool _isLoaded;
    bool _polling;
    bool _pollPaused;
    bool _disposed;
    string _status = "Reading BIOS settings…";
    bool _statusIsError;
    double _chargeStart, _chargeStop;
    int _startMin, _startMax = 100, _stopMin, _stopMax = 100;

    public MainViewModel() : this(new WindowsPowerModeClient(), WindowsPowerModeClient.ReadLinkPreference()) { }

    internal MainViewModel(IWindowsPowerModeClient winPower, bool linkWindowsPowerMode)
    {
        _winPower = winPower;
        _linkWindowsPowerMode = linkWindowsPowerMode;
        _pollTimer.Tick += PollTimer_Tick;
        _fanDebounce.Tick += FanDebounce_Tick;
    }

    public string AppVersion => "v" + (typeof(MainViewModel).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion.Split('+')[0]
        ?? typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "unknown");

    public bool AdminPasswordSet => _state?.AdminPasswordSet ?? false;
    public bool HasCharging => _state?.HasCharging ?? false;
    public bool HasCustomThresholds => _state?.HasCustomThresholds ?? false;
    public bool ChargingMissing => _state is not null && !HasCharging;

    public bool HasThermal => _state?.HasThermal ?? false;
    public bool ThermalMissing => _state is not null && !HasThermal;

    public bool HasFans => _fanState?.IsSupported ?? false;
    public bool FansMissing => _fanState is { IsSupported: false };
    public string FansMissingNote => _fanState?.Note ?? "Manual fan control is not available on this firmware.";
    public bool IsCustomFan => HasFans && _fanMode == FanMode.Custom;
    public int FanMinRpm => FanController.MinTargetRpm;
    public int FanMaxRpm => FanController.MaxTargetRpm;
    public int FanRpmStep => FanController.TargetRpmStep;

    public bool CanEditCharging => !IsBusy && !_isSwitchingFan && !_isSwitchingThermal && HasCharging && !AdminPasswordSet;
    public bool CanEditThermal => !IsBusy && !_isSwitchingFan && !_isSwitchingThermal && HasThermal && !AdminPasswordSet;
    public bool CanEditFans => !IsBusy && !_isSwitchingFan && !_isSwitchingThermal && HasFans;
    public bool CanLinkWindowsPower => CanEditThermal && _windowsPowerMode is not null;

    public bool LinkWindowsPowerMode
    {
        get => _linkWindowsPowerMode;
        set
        {
            if (!Set(ref _linkWindowsPowerMode, value)) return;
            WindowsPowerModeClient.WriteLinkPreference(value);
            Refresh();
            if (value && HasThermal && _state?.ThermalMode is { } mode && !IsBusy && !_isSwitchingThermal)
                _ = SyncWindowsPowerToThermalAsync(mode);
        }
    }

    public double TargetFanRpm
    {
        get => _targetFanRpm;
        set
        {
            var snapped = Math.Clamp(Math.Round(value / FanController.TargetRpmStep) * FanController.TargetRpmStep,
                FanController.MinTargetRpm, FanController.MaxTargetRpm);
            if (!Set(ref _targetFanRpm, snapped)) return;
            OnPropertyChanged(nameof(TargetFanRpmLabel));
            if (_fanMode == FanMode.Custom && HasFans)
            {
                _pendingCustomRpm = (int)snapped;
                _fanDebounce.Stop();
                _fanDebounce.Start();
            }
        }
    }

    public string TargetFanRpmLabel => $"{(int)TargetFanRpm:N0}";

    public DeviceInfo Device { get; } = SystemInfo.Device();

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
            return _linkWindowsPowerMode && _windowsPowerMode is not null
                ? $"{ActiveThermal} · {ActiveWindowsPowerMode}"
                : ActiveThermal;
        }
    }

    public string ThermalDescription
    {
        get
        {
            var baseDesc = ThermalOptions.FirstOrDefault(o => o.IsActive)?.Description ?? "";
            if (_windowsPowerMode is not { } win) return baseDesc;
            var suffix = _linkWindowsPowerMode
                ? $"Linked: {WindowsPowerModeClient.Label(win)}."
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
        { Mode: FanMode.Custom, TargetRpm: { } target } =>
            FanRpmReadout.Length > 0 ? $"Custom {target:N0} · {FanRpmReadout}" : $"Custom {target:N0} RPM",
        _ => FanRpmReadout.Length > 0 ? $"Auto · {FanRpmReadout}" : "Auto"
    };

    public string FanDescription => _fanMode == FanMode.Custom
        ? $"Holds target RPM ({FanMinRpm:N0}–{FanMaxRpm:N0}). Stays active if closed; resets on sleep."
        : "BIOS controls fan speed automatically. Click Auto anytime to restore.";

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
    public bool CanRefresh => !IsBusy && !_isSwitchingFan && !_isSwitchingThermal;
    public bool IsWriting => _isApplying || _isSwitchingFan || _isSwitchingThermal;

    string? SelectedCharge => ChargeOptions.FirstOrDefault(o => o.IsSelected)?.Value;

    public Task LoadAsync() => RunAsync("Reading BIOS…", () =>
    {
        _settings ??= new PowerSettings(new BiosClient());
        var power = _settings.Read();
        var fan = ReadFanSafely(_fanMode, _fanMode == FanMode.Custom ? (int)_targetFanRpm : null);
        var winMode = _winPower.Read();
        return (power, fan, winMode);
    });

    public async Task SetThermalModeAsync(string mode)
    {
        if (!CanEditThermal || _settings is null || _state is null) return;
        _isSwitchingThermal = true;
        Refresh();
        StatusIsError = false;
        Status = $"Setting thermal profile to {PowerSettings.ThermalModeLabel(mode)}…";
        try
        {
            if (string.Equals(mode, "Cool", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(mode, "Quiet", StringComparison.OrdinalIgnoreCase))
                _preferredEfficiencyThermal = mode;

            var settings = _settings;
            var link = _linkWindowsPowerMode;
            var (after, winMode) = await Task.Run(() =>
            {
                var updated = settings.SetThermalMode(mode);
                var currentWin = _winPower.Read();
                if (link && WindowsPowerModeClient.ForThermalMode(updated.ThermalMode) is { } desiredWin)
                {
                    _winPower.Set(desiredWin);
                    currentWin = _winPower.Read() ?? desiredWin;
                }
                return (updated, currentWin);
            });
            _windowsPowerMode = winMode;
            PopulateThermal(after);
            Status = link && winMode is not null
                ? $"Thermal profile: {ActiveThermal} · Windows: {ActiveWindowsPowerMode}"
                : $"Thermal profile: {ActiveThermal}";
        }
        catch (Exception e) when (e is BiosException or ArgumentException or UnauthorizedAccessException
            or Win32Exception or System.IO.IOException or System.Security.SecurityException)
        {
            StatusIsError = true;
            Status = e.Message;
            if (_settings is not null)
            {
                try { PopulateThermal(await Task.Run(_settings.Read)); }
                catch (Exception readErr) when (readErr is BiosException or ArgumentException) { }
            }
        }
        finally
        {
            _isSwitchingThermal = false;
            Refresh();
        }
    }

    async Task SyncWindowsPowerToThermalAsync(string thermalMode)
    {
        if (WindowsPowerModeClient.ForThermalMode(thermalMode) is not { } desiredWin) return;
        try
        {
            var actual = await Task.Run(() =>
            {
                _winPower.Set(desiredWin);
                return _winPower.Read() ?? desiredWin;
            });
            if (_disposed) return;
            _windowsPowerMode = actual;
            StatusIsError = false;
            Status = $"Linked Windows power mode: {WindowsPowerModeClient.Label(actual)}";
            Refresh();
        }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException)
        {
            if (_disposed) return;
            StatusIsError = true;
            Status = e.Message;
            Refresh();
        }
    }

    async Task SyncThermalToWindowsPowerAsync(string targetThermal, WindowsPowerMode sourceWin)
    {
        if (_settings is null || _state is null || IsBusy || _isSwitchingThermal || _isSwitchingFan || AdminPasswordSet) return;
        _isSwitchingThermal = true;
        Refresh();
        try
        {
            var after = await Task.Run(() => _settings.SetThermalMode(targetThermal));
            if (_disposed) return;
            PopulateThermal(after);
            StatusIsError = false;
            Status = $"Synced thermal profile to {ActiveThermal} (Windows: {WindowsPowerModeClient.Label(sourceWin)})";
        }
        catch (Exception e) when (e is BiosException or ArgumentException or UnauthorizedAccessException
            or System.IO.IOException or System.Security.SecurityException)
        {
            if (_disposed) return;
            StatusIsError = true;
            Status = e.Message;
        }
        finally
        {
            _isSwitchingThermal = false;
            Refresh();
        }
    }

    public async Task SetFanModeAsync(FanMode mode)
    {
        if (!HasFans) return;
        _fanDebounce.Stop();
        if (mode == FanMode.Auto) _pendingCustomRpm = null;
        if (IsBusy || _isSwitchingFan || _isSwitchingThermal)
        {
            if (mode == FanMode.Custom) _pendingCustomRpm = (int)_targetFanRpm;
            return;
        }
        await ApplyFanChangeAsync(mode, mode == FanMode.Custom ? (int)_targetFanRpm : null);
    }

    async Task ApplyFanChangeAsync(FanMode mode, int? customRpm)
    {
        _isSwitchingFan = true;
        Refresh();
        StatusIsError = false;
        Status = mode == FanMode.Custom ? $"Setting fans to {customRpm:N0} RPM…" : "Restoring Auto fan control…";
        try
        {
            _fanController ??= new FanController(new DellFanClient());
            var snapshot = await Task.Run(() => mode == FanMode.Custom
                ? _fanController.SetCustomRpm(customRpm!.Value)
                : _fanController.SetAuto());
            PopulateFans(snapshot);
            Status = mode == FanMode.Custom
                ? $"Fans targeting {snapshot.TargetRpm:N0} RPM"
                : "BIOS automatic fan control active";
        }
        catch (Exception e) when (e is BiosException or ArgumentException or UnauthorizedAccessException
            or System.IO.IOException or System.Security.SecurityException)
        {
            StatusIsError = true;
            Status = e.Message;
            var currentMode = _fanMode;
            var currentTarget = currentMode == FanMode.Custom ? (int?)_targetFanRpm : null;
            PopulateFans(await Task.Run(() => ReadFanSafely(currentMode, currentTarget)));
        }
        finally
        {
            _isSwitchingFan = false;
            Refresh();
        }

        // If the user continued dragging the slider while a write was in flight, apply the latest value once.
        if (_pendingCustomRpm is { } next && _fanMode == FanMode.Custom && HasFans && !IsBusy && !_isSwitchingThermal && !_disposed)
        {
            _pendingCustomRpm = null;
            if (next != _fanState?.TargetRpm)
                await ApplyFanChangeAsync(FanMode.Custom, next);
        }
    }

    async void FanDebounce_Tick(object? sender, EventArgs e)
    {
        _fanDebounce.Stop();
        if (_disposed || _fanMode != FanMode.Custom || !HasFans || _pendingCustomRpm is not { } target) return;
        if (IsBusy || _isSwitchingFan || _isSwitchingThermal) return;
        _pendingCustomRpm = null;
        if (target == _fanState?.TargetRpm) return;
        await ApplyFanChangeAsync(FanMode.Custom, target);
    }

    public async Task ApplyAsync()
    {
        if (_settings is null || _state is null || !HasChanges || IsBusy || AdminPasswordSet) return;
        var (settings, state, change) = (_settings, _state, Pending());
        _isApplying = true;
        OnPropertyChanged(nameof(ApplyLabel));
        try
        {
            await RunAsync("Writing to BIOS…", () => (settings.Apply(state, change), _fanState, _winPower.Read()));
        }
        finally
        {
            _isApplying = false;
            OnPropertyChanged(nameof(ApplyLabel));
        }
    }

    public void PauseFanPolling() { _pollPaused = true; _pollTimer.Stop(); }

    public void ResumeFanPolling()
    {
        _pollPaused = false;
        if (_disposed || !ShouldPoll || _pollTimer.IsEnabled) return;
        _pollTimer.Start();
        _ = PollSystemAsync();
    }

    bool ShouldPoll => HasFans || (HasThermal && _windowsPowerMode is not null);

    public void Dispose()
    {
        _disposed = true;
        _pollTimer.Stop();
        _pollTimer.Tick -= PollTimer_Tick;
        _fanDebounce.Stop();
        _fanDebounce.Tick -= FanDebounce_Tick;
        Live.Dispose();
    }

    FanSnapshot ReadFanSafely(FanMode mode, int? targetRpm = null)
    {
        try
        {
            _fanController ??= new FanController(new DellFanClient());
            return _fanController.Read(mode, targetRpm);
        }
        catch (Exception e) when (e is BiosException or UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
        {
            return new FanSnapshot(false, FanMode.Auto, [], null, e.Message);
        }
    }

    async void PollTimer_Tick(object? sender, EventArgs e) => await PollSystemAsync();

    async Task PollSystemAsync()
    {
        if (_disposed || _pollPaused || _polling || IsBusy || _isSwitchingFan || _isSwitchingThermal || !ShouldPoll) return;
        _polling = true;
        WindowsPowerMode? externalWinChange = null;
        try
        {
            var pollFans = HasFans && _fanController is not null;
            var mode = _fanMode;
            var target = mode == FanMode.Custom ? (int?)_targetFanRpm : null;
            var (snapshot, winMode) = await Task.Run(() =>
            {
                var f = pollFans ? _fanController!.Read(mode, target) : null;
                var w = _winPower.Read();
                return (f, w);
            });
            if (_disposed || IsBusy || _isSwitchingFan || _isSwitchingThermal) return;

            if (snapshot is not null)
                _fanState = snapshot with { Mode = _fanMode, TargetRpm = _fanMode == FanMode.Custom ? (int?)_targetFanRpm : null };

            if (winMode != _windowsPowerMode)
            {
                var hadPrevious = _windowsPowerMode is not null;
                _windowsPowerMode = winMode;
                if (hadPrevious && winMode is { } changedWin && _linkWindowsPowerMode)
                    externalWinChange = changedWin;
            }

            OnPropertyChanged(nameof(FanRpmReadout));
            OnPropertyChanged(nameof(ActiveFanSummary));
            OnPropertyChanged(nameof(ActiveWindowsPowerMode));
            OnPropertyChanged(nameof(ActiveThermalSummary));
            OnPropertyChanged(nameof(ThermalDescription));
            SyncLiveMetrics();
        }
        catch (Exception e) when (e is BiosException or UnauthorizedAccessException or System.IO.IOException or System.Security.SecurityException)
        {
            // Keep existing controls usable if a transient SMM read fails; next tick retries.
        }
        finally
        {
            _polling = false;
        }

        if (externalWinChange is { } nextWin && _state is { HasThermal: true } state && !AdminPasswordSet)
        {
            var targetThermal = WindowsPowerModeClient.ForWindowsPowerMode(nextWin, state.AvailableThermalModes, _preferredEfficiencyThermal);
            if (targetThermal is not null && !string.Equals(targetThermal, state.ThermalMode, StringComparison.OrdinalIgnoreCase))
                await SyncThermalToWindowsPowerAsync(targetThermal, nextWin);
        }
    }

    public void Revert() { if (_state is not null) Populate(_state); }

    public async Task RefreshOnActivationAsync()
    {
        if (_settings is null || IsBusy || _isSwitchingThermal || _isSwitchingFan) return;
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
            if (fan is not null) PopulateFans(fan);
            UpdatePollTimer();
            IsLoaded = true;
            Status = _isApplying ? $"Verified in BIOS · {ActiveCharge}" : $"Read at {DateTime.Now:HH:mm:ss}";
        }
        catch (Exception e) when (e is BiosException or ArgumentException or FormatException or OverflowException
            or System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            StatusIsError = true;
            Status = e.Message;
            // Firmware writes are not a transaction. Show what actually survived a partial failure.
            if (_isApplying && _settings is not null)
            {
                try { Populate(await Task.Run(_settings.Read)); Status += " Current BIOS settings have been re-read."; }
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
        if (!_disposed && !_pollPaused && ShouldPoll)
        {
            if (!_pollTimer.IsEnabled) _pollTimer.Start();
        }
        else
        {
            _pollTimer.Stop();
        }
    }

    void PopulateFans(FanSnapshot fan)
    {
        _fanState = fan;
        _fanMode = fan.Mode;
        if (fan.TargetRpm is { } t)
        {
            _targetFanRpm = t;
            OnPropertyChanged(nameof(TargetFanRpm));
            OnPropertyChanged(nameof(TargetFanRpmLabel));
        }
        FanOptions.Clear();
        if (fan.IsSupported)
        {
            FanOptions.Add(new OptionViewModel(
                new(nameof(FanMode.Auto), "Auto", "BIOS manages fan speeds automatically."),
                fan.Mode == FanMode.Auto,
                _ => { }));
            FanOptions.Add(new OptionViewModel(
                new(nameof(FanMode.Custom), "Custom", $"Set a custom target RPM ({FanMinRpm:N0}–{FanMaxRpm:N0})."),
                fan.Mode == FanMode.Custom,
                _ => { }));
        }
        UpdatePollTimer();
        Refresh();
    }

    void PopulateThermal(PowerState state)
    {
        _state = _state is null
            ? state
            : _state with { ThermalMode = state.ThermalMode, ThermalModes = state.AvailableThermalModes, AdminPasswordSet = state.AdminPasswordSet };

        if (string.Equals(state.ThermalMode, "Cool", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(state.ThermalMode, "Quiet", StringComparison.OrdinalIgnoreCase))
            _preferredEfficiencyThermal = state.ThermalMode!;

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
        _linkWindowsPowerMode);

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
        OnPropertyChanged(nameof(HasFans));
        OnPropertyChanged(nameof(FansMissing));
        OnPropertyChanged(nameof(FansMissingNote));
        OnPropertyChanged(nameof(IsCustomFan));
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
        SyncLiveMetrics();
    }
}
