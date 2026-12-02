using System.Diagnostics;
using System.ServiceProcess;
using XpsManager.Core;

namespace XpsManager.App;

public static class Program
{
    /// <summary>Signalled by a second launch so the running instance shows its window (it may be hidden in the tray).</summary>
    internal const string ShowEventName = @"Local\XpsManager.ShowWindow.v1";

    /// <summary>Started at sign-in by the scheduled task: run in the notification area without opening the window.</summary>
    public static bool StartHidden { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--service"])
        {
            AppLog.IsService = true;
            ServiceBase.Run(new XpsManagerService());
            return;
        }
        if (args is ["--tray"]) StartHidden = true;
        else if (args is [Updater.AfterUpdateArgument, var pid]) WaitForPreviousCopy(pid);
        else if (args.Length != 0)
        {
            Environment.ExitCode = 2;
            return;
        }

        using var instanceMutex = new Mutex(false, @"Local\XpsManager.UiInstance.v1");
        var acquired = false;
        try
        {
            try { acquired = instanceMutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { acquired = true; }

            if (!acquired)
            {
                // A sign-in launch has nothing to show if XPS Manager is already running.
                if (!StartHidden) SignalExistingInstance();
                return;
            }

            using var show = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var app = new App(show);
            app.InitializeComponent();
            app.Run();
        }
        finally
        {
            if (acquired) instanceMutex.ReleaseMutex();
        }
    }

    /// <summary>A portable update starts the new copy before the old one exits; let the old copy finish first.</summary>
    static void WaitForPreviousCopy(string pidText)
    {
        if (!int.TryParse(pidText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var pid)) return;
        try
        {
            using var previous = Process.GetProcessById(pid);
            previous.WaitForExit(TimeSpan.FromSeconds(30));
        }
        catch (ArgumentException) { /* Already exited. */ }
        catch (InvalidOperationException) { }
    }

    static void SignalExistingInstance()
    {
        try
        {
            using var show = EventWaitHandle.OpenExisting(ShowEventName);
            show.Set();
        }
        catch (Exception e) when (e is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
            Trace.TraceError("Could not reach the running XPS Manager: " + e.Message);
        }
    }
}
