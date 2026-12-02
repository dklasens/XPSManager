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
    PolicyEngine? _engine;
    bool _fanControl;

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
            _engine = PolicyEngineFactory.Create("service", _store, out _fanControl);
            foreach (var guid in new[] { AcDcPowerSource, EnergySaverStatus, ConsoleDisplayState })
            {
                var id = guid;
                var handle = RegisterPowerSettingNotification(ServiceHandle, ref id, 1 /* DEVICE_NOTIFY_SERVICE_HANDLE */);
                if (handle == IntPtr.Zero) throw new Win32Exception();
                _notifications.Add(handle);
            }
            _engine.Start();
            AppLog.Info($"Service started (fan control {(_fanControl ? "available" : "not permitted on this model")}).");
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
                // Re-create the engine if fan permission changed (the unverified-model opt-in).
                bool allowed;
                try { allowed = FanSupport.CanWrite(SystemInfo.CurrentDevice, _store.Read().AllowUnverifiedFanControl); }
                catch (InvalidDataException) { allowed = _fanControl; }
                if (allowed != _fanControl)
                {
                    _engine?.Dispose();
                    _engine = PolicyEngineFactory.Create("service", _store, out _fanControl);
                    _engine.Start();
                }
                else _engine?.Signal("configuration changed", force: true);
                break;
            case Reassert:
                _engine?.Resumed();
                break;
        }
    }

    protected override void OnStop()
    {
        foreach (var handle in _notifications) UnregisterPowerSettingNotification(handle);
        _notifications.Clear();
        _engine?.Dispose(); // Returns the fans to BIOS control.
        _engine = null;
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
    public static bool IsInstalled() => Query(s => true);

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
