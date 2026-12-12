using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// LocalSystem service installed by the MSI. Hosts the <see cref="PolicyEngine"/>: follows the Windows power mode,
/// applies the mapped thermal profile and runs fan curves, with or without anyone signed in.
/// </summary>
public sealed class XpsManagerService : ServiceBase
{
    public const string Name = "XpsManagerService";
    /// <summary>Custom control: the configuration in HKLM changed.</summary>
    public const int ConfigurationChanged = 128;
    /// <summary>Custom control: re-assert fan control (the EC may have reset to automatic).</summary>
    public const int Reassert = 129;

    static readonly Guid AcDcPowerSource = new("5d3e9a59-e9d5-4b00-a6bd-ff34ff516548");
    static readonly Guid EnergySaverStatus = new("e00958c0-c213-4ace-ac77-fecced2eeea5");
    static readonly Guid ConsoleDisplayState = new("6fe69556-704a-47a0-8f24-c28d936fda47");

    readonly RegistryPolicyStore _store = new();
    readonly List<IntPtr> _notifications = [];
    volatile PolicyEngine? _engine;
    FanOwnership? _owner;
    bool _fanControl;
    Timer? _retry;
    readonly object _sync = new();
    int _pendingChecks;

    public XpsManagerService()
    {
        ServiceName = Name;
        CanHandlePowerEvent = true;
        CanHandleSessionChangeEvent = true;
        CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args)
    {
        try
        {
            RegistryPolicyStore.RemoveLegacy();
            // Take fan ownership, asking an app that hosts the engine itself to hand over first. If it doesn't within
            // the wait, start without fan control and keep asking.
            RequestAdditionalTime(20_000);
            _owner = FanOwnership.TryAcquire(TimeSpan.FromSeconds(10), askCurrentOwner: true);
            if (_owner?.WasAbandoned == true)
                AppLog.Info("The previous fan-control host exited without handing back; re-establishing fan control.");
            _engine = PolicyEngineFactory.Create("service", _store, _owner is not null, out _fanControl);
            foreach (var guid in new[] { AcDcPowerSource, EnergySaverStatus, ConsoleDisplayState })
            {
                var id = guid;
                var handle = RegisterPowerSettingNotification(ServiceHandle, ref id, 1 /* DEVICE_NOTIFY_SERVICE_HANDLE */);
                if (handle == IntPtr.Zero) throw new Win32Exception();
                _notifications.Add(handle);
            }
            _engine.Start();
            if (SystemInfo.CurrentDevice.Model == SystemInfo.UnknownModel || _owner is null)
                _retry = new Timer(_ => QueueRecheck(false), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
            AppLog.Info($"Service started (fan control {(_fanControl ? "available" : _owner is null ? "waiting for the app to hand over" : "not permitted on this model")}).");
        }
        catch (Exception e)
        {
            AppLog.Error("Service start failed: " + e.Message);
            OnStop();
            throw;
        }
    }

    protected override bool OnPowerEvent(PowerBroadcastStatus status)
    {
        switch (status)
        {
            case PowerBroadcastStatus.ResumeAutomatic or PowerBroadcastStatus.ResumeSuspend or PowerBroadcastStatus.ResumeCritical:
                _engine?.Resumed();
                QueueRecheck(false);
                break;
            case PowerBroadcastStatus.PowerStatusChange:
                _engine?.Signal("power status changed");
                break;
            default:
                // PBT_POWERSETTINGCHANGE (AC/DC, Energy saver, display on/off) arrives as an undefined enum value.
                if ((int)status == 0x8013) _engine?.Signal("power setting changed");
                break;
        }
        return true;
    }

    protected override void OnSessionChange(SessionChangeDescription change)
    {
        if (change.Reason == SessionChangeReason.SessionUnlock) _engine?.Signal("session unlocked");
    }

    protected override void OnCustomCommand(int command)
    {
        switch (command)
        {
            case ConfigurationChanged:
                QueueRecheck(true);
                break;
            case Reassert:
                _engine?.Resumed();
                break;
        }
    }

    void QueueRecheck(bool saved)
    {
        // Only one queued worker behind a slow handover. A save must survive overlapping wake events.
        if (Interlocked.Or(ref _pendingChecks, saved ? 2 : 1) != 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (_sync)
            {
                var changed = (Interlocked.Exchange(ref _pendingChecks, 0) & 2) != 0;
                if (_engine is null) return;
                try
                {
                    if (!RecheckLocked() && changed) _engine.Signal("configuration changed", force: true);
                }
                catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    AppLog.Error("Fan permission check failed: " + e.Message);
                    _retry ??= new Timer(_ => QueueRecheck(false));
                    _retry.Change(TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
                    if (changed) _engine.Signal("configuration changed", force: true);
                }
            }
        });
    }

    /// <summary>
    /// Re-creates the engine when fan permission changed: the unverified-model opt-in, or the model becoming
    /// readable after an early-boot WMI failure. Returns true when the engine was re-created.
    /// </summary>
    bool RecheckLocked()
    {
        if (_engine is null) return false; // Stopped.
        _owner ??= FanOwnership.TryAcquire(TimeSpan.FromSeconds(5), askCurrentOwner: true);
        bool allowed;
        try { allowed = _owner is not null && FanSupport.CanWrite(SystemInfo.CurrentDevice, _store.Read().AllowUnverifiedFanControl); }
        catch (InvalidDataException) { return false; }
        if (SystemInfo.CurrentDevice.Model != SystemInfo.UnknownModel && _owner is not null) _retry?.Change(Timeout.Infinite, Timeout.Infinite);
        if (allowed == _fanControl) return false;
        // A transient read failure during construction must leave the running controller intact.
        var replacement = PolicyEngineFactory.Create("service", _store, _owner is not null, out var available);
        _engine.Dispose();
        _engine = replacement;
        _fanControl = available;
        _engine.Start();
        AppLog.Info($"Fan control {(_fanControl ? "enabled" : "disabled")} after a permission change.");
        return true;
    }

    protected override void OnStop()
    {
        lock (_sync)
        {
            _retry?.Dispose();
            _retry = null;
            _engine?.Dispose(); // Returns the fans to BIOS control before ownership is released.
            _engine = null;
            _owner?.Dispose();
            _owner = null;
        }
        foreach (var handle in _notifications) UnregisterPowerSettingNotification(handle);
        _notifications.Clear();
    }

    protected override void OnShutdown() => OnStop();

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr RegisterPowerSettingNotification(IntPtr recipient, ref Guid setting, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UnregisterPowerSettingNotification(IntPtr handle);
}

/// <summary>How the app finds and talks to the service. The app is elevated, so it may send custom controls.</summary>
public static class BackgroundService
{
    /// <summary>
    /// Whether the service exists. A ServiceController for a missing service only throws when it is used, so this reads
    /// its status; access denied means the service exists but this process may not query it.
    /// </summary>
    public static bool IsInstalled() => Exists(XpsManagerService.Name);

    /// <summary>Whether a service exists: true when running, stopped, or present but not queryable (access denied).</summary>
    public static bool Exists(string name)
    {
        try
        {
            using var service = new ServiceController(name);
            _ = service.Status;
            return true;
        }
        catch (InvalidOperationException e) when (e.InnerException is Win32Exception { NativeErrorCode: 5 }) { return true; }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return false; }
    }

    public static bool IsRunning() => Query(s => s.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending);

    /// <summary>Tells the service that HKLM configuration changed. Returns false when the service isn't running.</summary>
    public static bool NotifyConfigurationChanged() => Send(XpsManagerService.ConfigurationChanged);

    public static bool Send(int command)
    {
        try
        {
            using var service = new ServiceController(XpsManagerService.Name);
            if (service.Status != ServiceControllerStatus.Running) return false;
            service.ExecuteCommand(command);
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    static bool Query(Func<ServiceController, bool> test)
    {
        try
        {
            using var service = new ServiceController(XpsManagerService.Name);
            return test(service);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            return false; // Not installed.
        }
    }
}
