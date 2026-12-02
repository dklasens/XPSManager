using System.Diagnostics;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>The App tab: appearance, tray and sign-in, updates, fan permission and diagnostics.</summary>
public sealed class AppTabViewModel(QuickActions actions, UpdateCoordinator updates) : Observable
{
    string _status = "";
    bool _statusIsError;
    bool? _startup;

    public UpdateCoordinator Updates => updates;

    /// <summary>The Segment style's "active" marker binds to this; theme choices don't use it.</summary>
    public bool IsActive => false;

    public string Version => updates.CurrentVersion;
    public string InstallText => updates.Kind == InstallKind.Msi
        ? "Installed with the MSI. Updates install the next MSI and restart XPS Manager."
        : "Portable copy. Updates replace this EXE in place. Install the MSI for the background service and Start with Windows.";

    public bool ThemeSystem { get => AppSettings.Theme == ThemePreference.System; set { if (value) SetTheme(ThemePreference.System); } }
    public bool ThemeLight { get => AppSettings.Theme == ThemePreference.Light; set { if (value) SetTheme(ThemePreference.Light); } }
    public bool ThemeDark { get => AppSettings.Theme == ThemePreference.Dark; set { if (value) SetTheme(ThemePreference.Dark); } }

    void SetTheme(ThemePreference theme)
    {
        if (AppSettings.Theme == theme) return;
        if (System.Windows.Application.Current is App app) app.ApplyTheme(theme);
        else AppSettings.Theme = theme;
    }

    public bool KeepInTray
    {
        get => AppSettings.KeepInTray;
        set
        {
            if (System.Windows.Application.Current is App app) app.SetKeepInTray(value);
            else AppSettings.KeepInTray = value;
            OnPropertyChanged();
        }
    }

    public bool StartupSupported => StartupTask.IsSupported;
    public string StartupNote => StartupSupported
        ? "Starts XPS Manager in the notification area when you sign in, without a UAC prompt."
        : "Available in the installed version: an elevated sign-in task must point to a protected folder.";

    public bool StartWithWindows
    {
        get => _startup ??= StartupSupported && StartupTask.IsEnabled();
        set
        {
            try
            {
                if (value) StartupTask.Enable(); else StartupTask.Disable();
                _startup = value;
                Report(value ? "XPS Manager will start in the tray when you sign in." : "Start with Windows turned off.");
                if (value && !AppSettings.KeepInTray) KeepInTray = true;
            }
            catch (Exception e) when (e is InvalidOperationException or UnauthorizedAccessException or IOException or System.ComponentModel.Win32Exception)
            {
                Report(e.Message, error: true);
            }
            OnPropertyChanged();
        }
    }

    public bool AllowUnverifiedFans
    {
        get => actions.Policy.SafeRead().AllowUnverifiedFanControl;
        set
        {
            try
            {
                actions.Policy.Save(actions.Policy.SafeRead() with { AllowUnverifiedFanControl = value });
                Report(value ? "Fan control enabled for this unverified model. Watch temperatures closely." : "Fan writes limited to verified models.");
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
                Report(e.Message, error: true);
            }
            OnPropertyChanged();
            FanPermissionChanged?.Invoke();
        }
    }

    public bool ModelVerified => FanSupport.IsVerified(SystemInfo.CurrentDevice);
    public bool ShowUnverifiedOption => !ModelVerified;

    public event Action? FanPermissionChanged;

    public string Status { get => _status; private set => Set(ref _status, value); }
    public bool StatusIsError { get => _statusIsError; private set => Set(ref _statusIsError, value); }

    void Report(string message, bool error = false)
    {
        StatusIsError = error;
        Status = message;
    }

    public async Task SaveDiagnosticsAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"xps-manager-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.txt",
            Filter = "Text files (*.txt)|*.txt",
        };
        if (dialog.ShowDialog() != true) return;
        Report("Collecting diagnostics…");
        var text = await Task.Run(() => Diagnostics.Build(actions.Policy));
        await File.WriteAllTextAsync(dialog.FileName, text);
        Report("Diagnostics saved. Battery serial and PPID are not included.");
    }

    public void OpenLogFolder()
    {
        var dir = MachineData.SecureDirectory("Logs");
        if (dir is null) { Report("The log folder is unavailable.", error: true); return; }
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"), $"\"{dir}\"") { UseShellExecute = false });
    }

    public static void OpenUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "ms-settings")) return;
        // XPS Manager runs elevated. Handing the URL to Explorer opens it in the user's normal, non-elevated
        // shell, so the browser does not inherit administrator rights.
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        Process.Start(new ProcessStartInfo(explorer, $"\"{uri.AbsoluteUri}\"") { UseShellExecute = false });
    }
}
