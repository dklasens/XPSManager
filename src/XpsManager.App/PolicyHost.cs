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

    readonly IPolicyStore _store;
    readonly SynchronizationContext? _context = SynchronizationContext.Current;
    readonly Timer? _poll;
    readonly object _lifecycle = new();
    volatile PolicyEngine? _local;
    FanOwnership? _owner;
    RegisteredWaitHandle? _releaseWait;
    RegisteredWaitHandle? _configWait;
    volatile bool _fanControlAvailable;
    volatile bool _disposed;
    bool _localPermission;
    int _notifyPending;

    public PolicyHost()
    {
        _store = new RegistryPolicyStore();
        _poll = new Timer(_ => Reconcile());
        Reconcile();
        _poll.Change(ServicePoll, ServicePoll);
    }

    // In-memory editor tests never acquire ownership or connect to the service.
    internal PolicyHost(IPolicyStore store) => _store = store;

    public IPolicyStore Store => _store;
    public bool ServiceRunning { get; private set; }
    public bool ServiceInstalled { get; private set; }
    public bool RunsLocally => _local is not null;
    public bool FanControlAvailable => _fanControlAvailable;

    public event Action? Changed;

    /// <summary>Starts or stops the in-app engine depending on whether the service is running.</summary>
    public void Reconcile() => QueueReconcile(false);

    void QueueReconcile(bool saved)
    {
        if (_disposed || _poll is null) return;
        if (saved) Interlocked.Exchange(ref _notifyPending, 1);
        _ = Task.Run(() =>
        {
            lock (_lifecycle)
            {
                if (_disposed) return;
                try { ReconcileLocked(Interlocked.Exchange(ref _notifyPending, 0) != 0); }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    AppLog.Error("Could not refresh the automation host: " + e.Message);
                }
            }
        });
    }

    // The service can start or stop while only the tray is open; notice it without waiting for the window.
    void ReconcileLocked(bool saved)
    {
        var before = (ServiceInstalled, ServiceRunning, _fanControlAvailable, RunsLocally);
        var installed = BackgroundService.IsInstalled();
        var running = installed && BackgroundService.IsRunning();
        if (saved && running && !BackgroundService.NotifyConfigurationChanged())
            running = BackgroundService.IsRunning();
        var permission = SafeRead().AllowUnverifiedFanControl;
        if (running)
        {
            if (_local is not null) StopLocal();
            _fanControlAvailable = FanSupport.CanWrite(SystemInfo.CurrentDevice, permission);
        }
        else
        {
            if (_local is not null && (_localPermission != permission || (_owner is null && !FanOwnership.IsHeldElsewhere())))
                StopLocal();
            if (_local is null)
            {
                _localPermission = permission;
                StartLocal();
            }
            else if (saved) _local.Signal("configuration changed", force: true);
        }
        ServiceInstalled = installed;
        ServiceRunning = running;
        if (saved || before != (ServiceInstalled, ServiceRunning, _fanControlAvailable, RunsLocally))
            Post(() => { if (!_disposed) Changed?.Invoke(); });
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
        var saved = _store.Update(edit);
        QueueReconcile(true);
        return saved;
    }

    public PolicyStatus? Status => _store.ReadStatus();
    public FanLoopState? LocalFanState => _local?.FanState;
    public FanLoopStats? LocalFanStats => _local?.FanStats;

    // Include the first registry query and revision calculation in the worker operation.
    internal Task<(PolicyStatus? Status, bool Superseded)> WaitForAppliedAsync(PolicyConfiguration saved,
        DateTimeOffset asked, TimeSpan timeout, CancellationToken cancellation) =>
        Task.Run(() => PolicyConfirmation.WaitAsync(_store, saved, asked, timeout, cancellation), cancellation);

    void StartLocal()
    {
        try
        {
            // Without ownership (another host is still handing back) the app runs the thermal link only.
            _owner = FanOwnership.TryAcquire(TimeSpan.FromSeconds(1));
            if (_owner?.WasAbandoned == true)
                AppLog.Info("The previous fan-control host exited without handing back; re-establishing fan control.");
            _local = PolicyEngineFactory.Create("app", _store, _owner is not null, out var available);
            _fanControlAvailable = available;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _local.Start();
            _releaseWait = FanOwnership.OnReleaseRequested(Reconcile);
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
        _fanControlAvailable = false;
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
        _poll?.Dispose();
        lock (_lifecycle)
        {
            // A successful save immediately followed by Exit must still wake the installed service.
            if (Interlocked.Exchange(ref _notifyPending, 0) != 0) BackgroundService.NotifyConfigurationChanged();
            if (_local is not null || _owner is not null) StopLocal();
        }
    }
}
