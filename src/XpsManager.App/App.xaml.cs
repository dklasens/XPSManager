using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace XpsManager.App;

public partial class App : Application
{
    static int _fatalShown;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        base.OnStartup(e);
    }

    void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ReportFatalError(e.Exception, shutdown: true);
        e.Handled = true;
    }

    void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            ReportFatalError(ex, shutdown: false);
    }

    static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Trace.TraceError("Unobserved task exception: " + e.Exception);
        e.SetObserved();
    }

    internal static void ReportUnexpectedError(Exception e) => ReportFatalError(e, shutdown: true);

    internal static async void RunGuarded(Func<Task> action)
    {
        try { await action(); }
        catch (Exception e) { ReportUnexpectedError(e); }
    }

    static void ReportFatalError(Exception e, bool shutdown)
    {
        Trace.TraceError("Unhandled UI exception: " + e);
        if (Interlocked.Exchange(ref _fatalShown, 1) == 0)
        {
            try
            {
                MessageBox.Show(
                    $"XPS Manager encountered an unexpected error ({e.GetType().Name}) and needs to close.\n\n{e.Message}",
                    "XPS Manager",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            catch
            {
                // Avoid secondary crashes during teardown.
            }
        }
        if (shutdown && Current is { } app)
            app.Shutdown(1);
    }
}
