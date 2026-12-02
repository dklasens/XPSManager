using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace XpsManager.App;

public static class Program
{
    const int SwRestore = 9;

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Length != 0)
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
                ActivateExistingWindow();
                return;
            }

            var app = new App();
            app.InitializeComponent();
            app.Run();
        }
        finally
        {
            if (acquired) instanceMutex.ReleaseMutex();
        }
    }

    static void ActivateExistingWindow()
    {
        try
        {
            using var current = Process.GetCurrentProcess();
            foreach (var process in Process.GetProcessesByName(current.ProcessName))
            {
                using (process)
                {
                    if (process.Id == current.Id || process.SessionId != current.SessionId) continue;
                    var hwnd = process.MainWindowHandle;
                    if (hwnd == IntPtr.Zero) continue;
                    if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
                    SetForegroundWindow(hwnd);
                    return;
                }
            }
        }
        catch (Exception e)
        {
            Trace.TraceError("Could not activate existing XPS Manager window: " + e);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetForegroundWindow(IntPtr hWnd);
}
