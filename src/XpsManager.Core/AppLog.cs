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

    /// <summary>
    /// Returns the protected folder (creating it if needed), or null when it cannot be trusted. A folder is trusted only
    /// when it is not a reparse point, its owner is Administrators or SYSTEM, and nobody else may write, create, delete
    /// or re-permission anything in it. An elevated caller repairs a folder it owns whose permissions are too broad.
    /// </summary>
    public static string? SecureDirectory(string? child = null)
    {
        try
        {
            var path = child is null ? Root : Path.Combine(Root, child);
            foreach (var dir in child is null ? [Root] : new[] { Root, path })
            {
                var info = new DirectoryInfo(dir);
                // Created with its final permissions in one step: there is no moment when it inherits ProgramData's.
                if (!info.Exists) info.Create(ProtectedAcl());
                info.Refresh();
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint) || !IsTrustedOwner(info)) return null;
                if (!IsProtected(info))
                {
                    info.SetAccessControl(ProtectedAcl());
                    if (!IsProtected(info)) return null;
                }
            }
            return path;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException
            or InvalidOperationException or PrivilegeNotHeldException)
        {
            return null;
        }
    }

    public static DirectorySecurity ProtectedAcl()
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
        return owner is not null && IsTrustedSid(owner);
    }

    // Rights that let a principal change what is in the folder or who may change it. Generic bits appear in raw ACEs.
    const int WriteMask = (int)(FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes
        | FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.WriteAttributes | FileSystemRights.Delete
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x10000000 /* GENERIC_ALL */ | 0x40000000 /* GENERIC_WRITE */;

    /// <summary>True when only Administrators, SYSTEM and TrustedInstaller are allowed to modify the folder or its contents.</summary>
    public static bool IsProtected(DirectoryInfo info)
    {
        var rules = info.GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow || rule.IdentityReference is not SecurityIdentifier sid) continue;
            if (IsTrustedSid(sid) || sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid)) continue; // Creator Owner only matters if others can create.
            if (((int)rule.FileSystemRights & WriteMask) != 0) return false;
        }
        return true;
    }

    static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    static bool IsTrustedSid(SecurityIdentifier sid) =>
        sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid == TrustedInstaller;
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

    /// <summary>Set by the checks, so fake-firmware failures never reach the machine's log or the event log.</summary>
    public static bool TraceOnly { get; set; }

    public static void Write(string message, bool error)
    {
        Trace.WriteLine(message);
        if (TraceOnly) return;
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
