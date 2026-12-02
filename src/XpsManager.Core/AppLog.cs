using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace XpsManager.Core;

/// <summary>
/// %ProgramData%\XpsManager, protected so only Administrators and SYSTEM can write. Elevated code reads logs
/// and executes downloaded updates from here, so a folder a standard user could pre-create or redirect is refused.
/// </summary>
public static class MachineData
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "XpsManager");

    /// <summary>Returns the protected folder (creating it if needed), or null when it cannot be trusted.</summary>
    public static string? SecureDirectory(string? child = null)
    {
        try
        {
            var path = child is null ? Root : Path.Combine(Root, child);
            foreach (var dir in child is null ? [Root] : new[] { Root, path })
            {
                if (!Directory.Exists(dir))
                {
                    var created = Directory.CreateDirectory(dir);
                    created.SetAccessControl(ProtectedAcl());
                }
                var info = new DirectoryInfo(dir);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || !IsTrustedOwner(info))
                    return null;
            }
            return path;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException or InvalidOperationException)
        {
            return null;
        }
    }

    static DirectorySecurity ProtectedAcl()
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        acl.SetOwner(admins);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { admins, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        return acl;
    }

    static bool IsTrustedOwner(DirectoryInfo info)
    {
        var owner = info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
        return owner is not null && (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || owner.IsWellKnown(WellKnownSidType.LocalSystemSid));
    }
}

/// <summary>Small rolling log plus the Windows Application event log (when the installer registered the source).</summary>
public static class AppLog
{
    const string EventSource = "XPS Manager";
    const long MaxBytes = 512 * 1024;
    static readonly object Gate = new();
    static string? _file;
    static bool _resolved;

    public static void Info(string message) => Write(message, false);
    public static void Error(string message) => Write(message, true);

    public static void Write(string message, bool error)
    {
        Trace.WriteLine(message);
        if (error || IsService)
        {
            try
            {
                if (EventLog.SourceExists(EventSource))
                    EventLog.WriteEntry(EventSource, message, error ? EventLogEntryType.Error : EventLogEntryType.Information);
            }
            catch (Exception) { /* Logging must never take down a native callback or the service. */ }
        }
        lock (Gate)
        {
            try
            {
                var file = LogFile();
                if (file is null) return;
                if (File.Exists(file) && new FileInfo(file).Length > MaxBytes)
                    File.Move(file, file + ".1", overwrite: true);
                File.AppendAllText(file, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{(IsService ? "service" : "app")}] {(error ? "ERROR " : "")}{message}{Environment.NewLine}", Encoding.UTF8);
            }
            catch (Exception) { }
        }
    }

    /// <summary>The last lines of the log, for diagnostics export.</summary>
    public static IReadOnlyList<string> Tail(int lines)
    {
        lock (Gate)
        {
            try
            {
                var file = LogFile();
                return file is not null && File.Exists(file) ? File.ReadLines(file).TakeLast(lines).ToArray() : [];
            }
            catch (Exception) { return []; }
        }
    }

    public static bool IsService { get; set; }

    static string? LogFile()
    {
        if (_resolved) return _file;
        _resolved = true;
        var dir = MachineData.SecureDirectory("Logs");
        _file = dir is null ? null : Path.Combine(dir, "xpsmanager.log");
        return _file;
    }
}
