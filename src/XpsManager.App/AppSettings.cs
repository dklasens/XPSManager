using System.Diagnostics;
using System.Security;
using System.Text;
using Microsoft.Win32;
using XpsManager.Core;

namespace XpsManager.App;

public enum ThemePreference { System, Light, Dark }

/// <summary>Per-user app preferences in HKCU\Software\XpsManager (window behaviour, theme, updates).</summary>
public static class AppSettings
{
    const string KeyPath = @"Software\XpsManager";

    public static ThemePreference Theme
    {
        get => Enum.TryParse<ThemePreference>(Get("Theme") as string, out var t) ? t : ThemePreference.System;
        set => Set("Theme", value.ToString());
    }

    /// <summary>Closing the window keeps XPS Manager in the notification area.</summary>
    public static bool KeepInTray
    {
        get => Get("KeepInTray") is not int v || v != 0;
        set => Set("KeepInTray", value ? 1 : 0);
    }

    /// <summary>Left-click on the tray icon opens the quick panel (default) rather than the window.</summary>
    public static bool TrayQuickPanel
    {
        get => Get("TrayQuickPanel") is not int v || v != 0;
        set => Set("TrayQuickPanel", value ? 1 : 0);
    }

    /// <summary>The main window's last normal bounds, in DIPs: "left,top,width,height".</summary>
    public static System.Windows.Rect? WindowBounds
    {
        get
        {
            var parts = (Get("WindowBounds") as string)?.Split(',');
            if (parts is not { Length: 4 }) return null;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            return double.TryParse(parts[0], inv, out var l) && double.TryParse(parts[1], inv, out var t)
                && double.TryParse(parts[2], inv, out var w) && double.TryParse(parts[3], inv, out var h) && w > 0 && h > 0
                ? new System.Windows.Rect(l, t, w, h) : null;
        }
        set => Set("WindowBounds", value is { } r
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{r.Left:0},{r.Top:0},{r.Width:0},{r.Height:0}") : "");
    }

    public static bool CheckForUpdates
    {
        get => Get("CheckForUpdates") is not int v || v != 0;
        set => Set("CheckForUpdates", value ? 1 : 0);
    }

    public static DateTimeOffset? LastUpdateCheck
    {
        get => DateTimeOffset.TryParse(Get("LastUpdateCheck") as string, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at : null;
        set => Set("LastUpdateCheck", value?.ToString("O", System.Globalization.CultureInfo.InvariantCulture) ?? "");
    }

    /// <summary>A version the user chose to skip.</summary>
    public static string? SkippedVersion
    {
        get => Get("SkippedVersion") as string;
        set => Set("SkippedVersion", value ?? "");
    }

    static object? Get(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(name);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException or IOException) { return null; }
    }

    static void Set(string name, object value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
            key.SetValue(name, value);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or SecurityException or IOException) { }
    }
}

/// <summary>
/// "Start with Windows": a per-user scheduled task that runs XPS Manager elevated at sign-in, so the tray icon
/// starts without a UAC prompt. Only offered for the installed copy in Program Files: auto-elevating an EXE that a
/// standard user could replace would hand that user administrator rights.
/// </summary>
public static class StartupTask
{
    const string TaskName = "XPS Manager (tray)";

    public static string? ExecutablePath => Environment.ProcessPath;

    public static bool IsSupported => Updater.DetectInstallKind() == InstallKind.Msi;

    public static async Task<bool> IsEnabledAsync() => await RunAsync("/Query", "/TN", TaskName) == 0;

    public static async Task EnableAsync()
    {
        if (!IsSupported) throw new InvalidOperationException("Start with Windows needs the installed version of XPS Manager.");
        var exe = ExecutablePath ?? throw new InvalidOperationException("Cannot locate XPS Manager.");
        var user = SecurityElement.Escape($"{Environment.UserDomainName}\\{Environment.UserName}");
        var xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.4" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>Starts XPS Manager in the notification area at sign-in.</Description></RegistrationInfo>
              <Triggers><LogonTrigger><Enabled>true</Enabled><UserId>{user}</UserId><Delay>PT5S</Delay></LogonTrigger></Triggers>
              <Principals><Principal id="Author"><UserId>{user}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
              </Settings>
              <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>--tray</Arguments></Exec></Actions>
            </Task>
            """;
        var dir = MachineData.SecureDirectory() ?? throw new UnauthorizedAccessException("The protected XPS Manager data folder is unavailable.");
        var file = Path.Combine(dir, $"startup-task-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(file, xml, Encoding.Unicode);
            if (await RunAsync("/Create", "/F", "/TN", TaskName, "/XML", file) != 0)
                throw new InvalidOperationException("Windows Task Scheduler rejected the sign-in task.");
        }
        finally { File.Delete(file); }
    }

    public static async Task DisableAsync()
    {
        if (await RunAsync("/Delete", "/F", "/TN", TaskName) != 0 && await IsEnabledAsync())
            throw new InvalidOperationException("Could not remove the sign-in task.");
    }

    static async Task<int> RunAsync(params string[] args)
    {
        var psi = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start Task Scheduler.");
        try
        {
            await Task.WhenAll(p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync(), p.WaitForExitAsync())
                .WaitAsync(TimeSpan.FromSeconds(15));
            return p.ExitCode;
        }
        catch (TimeoutException)
        {
            if (!p.HasExited) p.Kill();
            throw new InvalidOperationException("Windows Task Scheduler did not respond within 15 seconds.");
        }
    }
}
