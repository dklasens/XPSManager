using Microsoft.Win32;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// Where the automation runs. With the service installed and running, the service owns it and the app only
/// edits configuration. Otherwise (portable copy, service stopped) the app hosts the same engine while it runs,
/// including in the notification area.
/// </summary>
public sealed class PolicyHost : IDisposable
{
    readonly RegistryPolicyStore _store = new();
    PolicyEngine? _local;
    bool _localFans;
    bool _disposed;

    public PolicyHost() => Reconcile();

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

    public PolicyConfiguration SafeRead()
    {
        try { return _store.Read(); }
        catch (InvalidDataException) { return PolicyConfiguration.Default; }
    }

    /// <summary>Saves configuration and has whichever host is active re-apply it.</summary>
    public void Save(PolicyConfiguration config)
    {
        var before = SafeRead();
        _store.Write(config);
        if (ServiceRunning && BackgroundService.NotifyConfigurationChanged()) { Changed?.Invoke(); return; }
        if (ServiceRunning) Reconcile(); // The service stopped since we last looked.
        if (_local is not null && before.AllowUnverifiedFanControl != config.AllowUnverifiedFanControl)
        {
            StopLocal();
            StartLocal();
        }
        else _local?.Signal("configuration changed", force: true);
        Changed?.Invoke();
    }

    public PolicyStatus? Status => _store.ReadStatus();
    public FanLoopState? LocalFanState => _local?.FanState;
    public FanLoopStats? LocalFanStats => _local?.FanStats;

    void StartLocal()
    {
        try
        {
            _local = PolicyEngineFactory.Create("app", _store, out _localFans);
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _local.Start();
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            AppLog.Error("Automation could not start in the app: " + e.Message);
            _local?.Dispose();
            _local = null;
        }
    }

    void StopLocal()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _local?.Dispose(); // Returns fans to BIOS control before the service takes over.
        _local = null;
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
        StopLocal();
    }
}
