using Microsoft.Win32;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// Where the automation runs. With the service installed and running, the service owns it and the app only
/// edits configuration. Otherwise (portable copy, service stopped) the app hosts the same engine while it runs,
/// including in the notification area. Manual fan control needs machine-wide <see cref="FanOwnership"/>: when the
/// service starts it asks for ownership, and the app returns the fans to the BIOS and hands over before the service
/// writes anything.
/// </summary>
public sealed class PolicyHost : IDisposable
{
    static readonly TimeSpan ServicePoll = TimeSpan.FromSeconds(15);

    readonly RegistryPolicyStore _store = new();
    readonly SynchronizationContext? _context = SynchronizationContext.Current;
    readonly Timer _poll;
    PolicyEngine? _local;
    FanOwnership? _owner;
    RegisteredWaitHandle? _releaseWait;
    RegisteredWaitHandle? _configWait;
    bool _localFans;
    bool _disposed;

    public PolicyHost()
    {
        _poll = new Timer(_ => Post(PollService));
        Reconcile();
        _poll.Change(ServicePoll, ServicePoll);
    }

    public IPolicyStore Store => _store;
    public bool ServiceRunning { get; private set; }
    public bool ServiceInstalled { get; private set; }
    public bool RunsLocally => _local is not null;
    public bool FanControlAvailable => ServiceRunning ? FanSupport.CanWrite(SystemInfo.CurrentDevice, SafeRead().AllowUnverifiedFanControl) : _localFans;

    public event Action? Changed;

    /// <summary>Starts or stops the in-app engine depending on whether the service is running.</summary>
    public void Reconcile()
    {
        if (_disposed) return;
        ServiceInstalled = BackgroundService.IsInstalled();
        ServiceRunning = ServiceInstalled && BackgroundService.IsRunning();
        if (ServiceRunning && _local is not null) StopLocal();
        else if (!ServiceRunning && _local is null) StartLocal();
        Changed?.Invoke();
    }

    // The service can start or stop while only the tray is open; notice it without waiting for the window.
    void PollService()
    {
        if (_disposed) return;
        var installed = BackgroundService.IsInstalled();
        var running = installed && BackgroundService.IsRunning();
        if (installed != ServiceInstalled || running != ServiceRunning || (!running && _local is null)) Reconcile();
        else if (!running && _owner is null && _localFans == false && _local is not null && !FanOwnership.IsHeldElsewhere())
        {
            // Started while another host was still handing back: take fan control now that it is free.
            StopLocal();
            StartLocal();
            Changed?.Invoke();
        }
    }

    public PolicyConfiguration SafeRead()
    {
        try { return _store.Read(); }
        catch (InvalidDataException) { return PolicyConfiguration.Default; }
    }

    /// <summary>
    /// Applies an edit to the latest saved configuration (so changes made elsewhere in the meantime are kept), has
    /// whichever host is active re-apply it, and returns what was saved.
    /// </summary>
    public PolicyConfiguration Save(Func<PolicyConfiguration, PolicyConfiguration> edit)
    {
        var before = SafeRead();
        var saved = _store.Update(edit);
        if (ServiceRunning && BackgroundService.NotifyConfigurationChanged()) { Changed?.Invoke(); return saved; }
        if (ServiceRunning) Reconcile(); // The service stopped since we last looked.
        if (_local is not null && before.AllowUnverifiedFanControl != saved.AllowUnverifiedFanControl)
        {
            StopLocal();
            StartLocal();
        }
        else _local?.Signal("configuration changed", force: true);
        Changed?.Invoke();
        return saved;
    }

    public PolicyStatus? Status => _store.ReadStatus();
    public FanLoopState? LocalFanState => _local?.FanState;
    public FanLoopStats? LocalFanStats => _local?.FanStats;

    /// <summary>
    /// Waits until the active host reports that it has applied <paramref name="saved"/>, or the timeout passes.
    /// Returns the matching status, or null when no host confirmed it.
    /// </summary>
    public async Task<PolicyStatus?> WaitForAppliedAsync(PolicyConfiguration saved, DateTimeOffset asked, TimeSpan timeout)
    {
        var revision = saved.Revision();
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Status is { } status && status.ConfigRevision == revision && status.UpdatedAt >= asked) return status;
            await Task.Delay(250);
        }
        return null;
    }

    void StartLocal()
    {
        try
        {
            // Without ownership (another host is still handing back) the app runs the thermal link only.
            _owner = FanOwnership.TryAcquire(TimeSpan.FromSeconds(1));
            if (_owner?.WasAbandoned == true)
                AppLog.Info("The previous fan-control host exited without handing back; re-establishing fan control.");
            _local = PolicyEngineFactory.Create("app", _store, _owner is not null, out _localFans);
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _local.Start();
            _releaseWait = FanOwnership.OnReleaseRequested(() => Post(Reconcile));
            _configWait = FanOwnership.OnConfigChanged(() => _local?.Signal("configuration changed", force: true));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            AppLog.Error("Automation could not start in the app: " + e.Message);
            StopLocal();
        }
    }

    void StopLocal()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _releaseWait?.Unregister(null);
        _releaseWait = null;
        _configWait?.Unregister(null);
        _configWait = null;
        _local?.Dispose(); // Returns fans to BIOS control before ownership passes to the service.
        _local = null;
        _owner?.Dispose();
        _owner = null;
        _localFans = false;
    }

    void Post(Action action)
    {
        if (_context is null) action();
        else _context.Post(_ => action(), null);
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) _local?.Resumed();
        else if (e.Mode == PowerModes.StatusChange) _local?.Signal("power status changed");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _poll.Dispose();
        StopLocal();
    }
}
