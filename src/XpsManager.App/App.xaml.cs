using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using XpsManager.Core;

namespace XpsManager.App;

public partial class App : Application
{
    static int _fatalShown;
    readonly EventWaitHandle? _showSignal;
    RegisteredWaitHandle? _showWait;
    TrayIcon? _tray;
    MainWindow? _window;
    QuickPanel? _quickPanel;
    bool _exiting;

    public App() : this(null) { }

    internal App(EventWaitHandle? showSignal) => _showSignal = showSignal;

    internal static new App Current => (App)Application.Current;
    internal PolicyHost Policy { get; private set; } = null!;
    internal QuickActions Actions { get; private set; } = null!;
    internal UpdateCoordinator Updates { get; private set; } = null!;
    /// <summary>Live readings shared by the window and the quick panel, so opening both does not double the sampling.</summary>
    internal TelemetryViewModel Telemetry { get; private set; } = null!;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        base.OnStartup(e);

        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        ThemeManager.Apply(this, ThemeManager.ResolveDark(AppSettings.Theme));
        Telemetry = new TelemetryViewModel();
        Policy = new PolicyHost();
        Actions = new QuickActions(Policy, new WindowsPowerModeClient());
        Updates = new UpdateCoordinator();
        Updates.Found += update =>
        {
            if (_window is null) _tray?.ShowNotice($"XPS Manager {update.Tag}", "An update is ready. Open XPS Manager to install it.");
        };
        Updates.Start();

        if (AppSettings.KeepInTray || Program.StartHidden) CreateTray();
        if (!Program.StartHidden) ShowMainWindow();

        if (_showSignal is not null)
            _showWait = ThreadPool.RegisterWaitForSingleObject(_showSignal,
                (_, _) => Dispatcher.BeginInvoke(ShowMainWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, args) =>
        {
            if (args.Category == Microsoft.Win32.UserPreferenceCategory.General && AppSettings.Theme == ThemePreference.System &&
                ThemeManager.SystemUsesDark() != ThemeManager.IsDark)
                Dispatcher.BeginInvoke(() => ApplyTheme(AppSettings.Theme));
        };
    }

    void CreateTray()
    {
        _tray ??= new TrayIcon(Actions, ShowMainWindow, ShowQuickPanel, ExitApp, ThemeManager.IsDark);
    }

    internal void SetKeepInTray(bool keep)
    {
        AppSettings.KeepInTray = keep;
        if (keep) CreateTray();
        else if (_window is not null) { _tray?.Dispose(); _tray = null; }
    }

    internal void ShowMainWindow()
    {
        if (_exiting) return;
        if (_window is null)
        {
            Policy.Reconcile();
            _window = new MainWindow();
            _window.Closed += (_, _) =>
            {
                _window = null;
                if (!_exiting && _tray is null) ExitApp();
            };
            _window.Show();
        }
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    /// <summary>Applies a theme in place: open windows keep their state. The tray menu is rebuilt for its colours.</summary>
    internal void ApplyTheme(ThemePreference preference)
    {
        AppSettings.Theme = preference;
        var dark = ThemeManager.ResolveDark(preference);
        if (dark == ThemeManager.IsDark) return;
        ThemeManager.Apply(this, dark);
        if (_tray is not null)
        {
            _tray.Dispose();
            _tray = null;
            CreateTray();
        }
    }

    /// <summary>The tray icon's left click: the quick panel, or the window when the panel is turned off.</summary>
    internal void ShowQuickPanel()
    {
        if (_exiting) return;
        if (!AppSettings.TrayQuickPanel) { ShowMainWindow(); return; }
        if (_quickPanel is { IsVisible: true }) { _quickPanel.Close(); return; }
        // The click that took focus from the panel has already closed it; don't reopen it straight away.
        if (DateTime.UtcNow - QuickPanel.LastClosed < TimeSpan.FromMilliseconds(400)) return;
        _quickPanel = new QuickPanel(Actions, Updates);
        _quickPanel.Closed += (_, _) => _quickPanel = null;
        _quickPanel.OpenNearTray();
    }

    internal void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _quickPanel?.Close();
        _window?.Close();
        _tray?.Dispose();
        _showWait?.Unregister(null);
        Updates.Dispose();
        Telemetry.Dispose();
        Policy.Dispose(); // Returns fans to the BIOS if the app was running the policy.
        Shutdown();
    }

    /// <summary>Exit after launching an update installer.</summary>
    internal void ExitForUpdate()
    {
        _exiting = true;
        _window?.CloseForRecreate();
        _tray?.Dispose();
        Policy.Dispose();
        Shutdown();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        Policy?.Dispose();
        base.OnSessionEnding(e);
    }

    void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ReportFatalError(e.Exception, shutdown: true);
        e.Handled = true;
    }

    void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            // Never leave fans in manual mode behind a crash.
            try { Policy?.Dispose(); } catch { }
            ReportFatalError(ex, shutdown: false);
        }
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
        AppLog.Error("Unhandled exception: " + e);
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
        if (shutdown && Application.Current is App app)
        {
            try { app.Policy?.Dispose(); } catch { }
            app.Shutdown(1);
        }
    }
}
