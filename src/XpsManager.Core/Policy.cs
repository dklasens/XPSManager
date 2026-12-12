using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace XpsManager.Core;

/// <param name="Thermal">Dell <c>ThermalManagement</c> value to apply in this Windows mode; null leaves it unchanged.</param>
/// <param name="Fan">Fan behaviour in this Windows mode.</param>
public sealed record ModeRule(string? Thermal, FanSetting Fan);

/// <summary>
/// Everything the background policy follows. Windows is the source of truth: when <see cref="LinkWindowsPowerMode"/>
/// is on, the active Windows power mode selects a <see cref="ModeRule"/>. When it is off, only <see cref="ManualFan"/> applies.
/// </summary>
public sealed record PolicyConfiguration
{
    public const int MinIntervalSeconds = 1;
    public const int MaxIntervalSeconds = 10;
    public const int MaxCurves = 8;

    public bool LinkWindowsPowerMode { get; init; }
    public IReadOnlyDictionary<WindowsPowerMode, ModeRule> Rules { get; init; } = DefaultRules;
    /// <summary>Fan behaviour while the link is off.</summary>
    public FanSetting ManualFan { get; init; } = FanSetting.Auto;
    public IReadOnlyList<FanCurve> Curves { get; init; } = FanCurve.Presets;
    /// <summary>
    /// When false, curves and fixed speeds give way to the BIOS on battery. On by default: measured on the DA14260,
    /// the loop costs about 0.1 W at the 4 s battery interval, and BIOS-auto rules never poll at all.
    /// </summary>
    public bool FanControlOnBattery { get; init; } = true;
    public int IntervalSeconds { get; init; } = 2;
    public int BatteryIntervalSeconds { get; init; } = 4;
    /// <summary>Allows fan writes on Dell models whose limits have not been validated.</summary>
    public bool AllowUnverifiedFanControl { get; init; }

    // Part of the revision so two identical saves cannot acknowledge one another.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Guid EditId { get; init; }

    public static IReadOnlyDictionary<WindowsPowerMode, ModeRule> DefaultRules { get; } = new Dictionary<WindowsPowerMode, ModeRule>
    {
        [WindowsPowerMode.EnergySaver] = new("Quiet", FanSetting.Auto),
        [WindowsPowerMode.BestPowerEfficiency] = new("Quiet", FanSetting.Auto),
        [WindowsPowerMode.Balanced] = new("Optimized", FanSetting.Auto),
        [WindowsPowerMode.BestPerformance] = new("UltraPerformance", FanSetting.Auto),
    };

    public static PolicyConfiguration Default { get; } = new();

    public FanCurve? FindCurve(string? name) => Curves.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.Ordinal));

    /// <summary>Repairs anything a hand-edited or older configuration could contain, so the service never acts on invalid input.</summary>
    public PolicyConfiguration Normalize()
    {
        var curves = (Curves ?? [])
            .Where(c => c is not null && c.Validate() is null)
            .GroupBy(c => c.Name, StringComparer.Ordinal).Select(g => g.First())
            .Take(MaxCurves).ToArray();
        var rules = DefaultRules.ToDictionary(p => p.Key, p =>
        {
            var rule = Rules?.GetValueOrDefault(p.Key) ?? p.Value;
            return new ModeRule(string.IsNullOrWhiteSpace(rule.Thermal) ? null : rule.Thermal.Trim(), (rule.Fan ?? FanSetting.Auto).Normalize(curves));
        });
        return this with
        {
            Rules = rules,
            Curves = curves,
            ManualFan = (ManualFan ?? FanSetting.Auto).Normalize(curves),
            IntervalSeconds = Math.Clamp(IntervalSeconds, MinIntervalSeconds, MaxIntervalSeconds),
            BatteryIntervalSeconds = Math.Clamp(BatteryIntervalSeconds, MinIntervalSeconds, MaxIntervalSeconds),
        };
    }

    /// <summary>The fan behaviour that applies for the given Windows mode.</summary>
    public FanSetting FanFor(WindowsPowerMode? mode) =>
        LinkWindowsPowerMode && mode is { } m && Rules.TryGetValue(m, out var rule) ? rule.Fan : ManualFan;

    /// <summary>Resolves a rule's thermal value against the profiles this BIOS advertises. Dell uses both Performance spellings.</summary>
    public static string? ResolveThermal(string? wanted, IEnumerable<string> available)
    {
        if (string.IsNullOrEmpty(wanted)) return null;
        var values = available.ToArray();
        var match = values.FirstOrDefault(v => string.Equals(v, wanted, StringComparison.OrdinalIgnoreCase));
        if (match is not null) return match;
        string? alias = wanted.ToLowerInvariant() switch
        {
            "ultraperformance" => "Performance",
            "performance" => "UltraPerformance",
            _ => null
        };
        return alias is null ? null : values.FirstOrDefault(v => string.Equals(v, alias, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The Windows mode whose rule applies <paramref name="thermal"/>, preferring the current mode, for linked thermal buttons.</summary>
    public WindowsPowerMode? ModeForThermal(string thermal, WindowsPowerMode? current, bool? onAc)
    {
        static bool Same(string? a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || (a is not null && ResolveThermal(a, [b]) is not null);
        if (current is { } c && c != WindowsPowerMode.EnergySaver && Rules.TryGetValue(c, out var currentRule) && Same(currentRule.Thermal, thermal))
            return c;
        WindowsPowerMode[] order = onAc == false
            ? [WindowsPowerMode.BestPowerEfficiency, WindowsPowerMode.Balanced, WindowsPowerMode.BestPerformance]
            : [WindowsPowerMode.BestPerformance, WindowsPowerMode.Balanced, WindowsPowerMode.BestPowerEfficiency];
        foreach (var mode in order)
            if (Rules.TryGetValue(mode, out var rule) && Same(rule.Thermal, thermal)) return mode;
        return null;
    }

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static PolicyConfiguration FromJson(string json) =>
        (JsonSerializer.Deserialize<PolicyConfiguration>(json, JsonOptions) ?? Default).Normalize();

    /// <summary>Short fingerprint of a saved configuration, so a writer can see when a host has applied its edit.</summary>
    public static string Revision(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16];

    public string Revision() => Revision(Normalize().ToJson());
}

/// <summary>What the policy host last did, for the UI and diagnostics. Written on change, never on a timer.</summary>
public sealed record PolicyStatus(
    string Host,
    DateTimeOffset UpdatedAt,
    WindowsPowerMode? WindowsMode,
    bool? OnAc,
    string? Thermal,
    string Fan,
    FanControlState FanState,
    int? TargetRpm,
    int? CpuTempC,
    string? LastTrigger,
    string? LastError,
    FanLoopStats? Loop,
    string? ConfigRevision = null,
    bool OwnsFans = false,
    FanSetting? EffectiveFan = null,
    string? FanError = null)
{
    public FanApplyResult ResultFor(FanSetting requested, WindowsPowerMode? scope)
    {
        if (EffectiveFan is null) return FanApplyResult.Unavailable;
        // LastError also includes independent thermal profile errors. Only a fan failure rejects this edit.
        if (FanError is not null || FanState is FanControlState.HandbackPending or FanControlState.SafetyBios)
            return FanApplyResult.Failed;
        if (scope is not null && scope != WindowsMode) return FanApplyResult.InactiveMode;
        if (FanState == FanControlState.Bios && requested.Kind != FanSettingKind.Auto)
            return FanApplyResult.DeferredToBios;
        if (FanState == FanControlState.Critical) return FanApplyResult.CriticalOverride;
        if (EffectiveFan != requested || (requested.Kind == FanSettingKind.Fixed && TargetRpm != requested.Rpm))
            return FanApplyResult.Pending;
        return FanApplyResult.Applied;
    }
}

public enum FanApplyResult { Applied, Pending, DeferredToBios, InactiveMode, CriticalOverride, Unavailable, Failed }

public sealed record FanEdit(PolicyConfiguration Saved, WindowsPowerMode? Scope)
{
    public FanSetting Requested => Saved.FanFor(Scope);
    public string Label => Scope is { } m ? $"{Requested.Label} in {WindowsPowerModeClient.Label(m)}" : Requested.Label;

    public FanApplyResult Result(PolicyStatus? status) => status is null || status.ConfigRevision != Saved.Revision()
        ? FanApplyResult.Pending : status.ResultFor(Requested, Scope);
}

/// <param name="Samples">Number of loop steps measured.</param>
/// <param name="MedianMs">Median duration of one step (temperature read plus any fan write).</param>
/// <param name="P95Ms">95th percentile step duration.</param>
/// <param name="CpuPercent">Process CPU use while the loop ran, as a share of one logical processor.</param>
public sealed record FanLoopStats(int IntervalSeconds, int Samples, double MedianMs, double P95Ms, double MaxMs, double? CpuPercent, int Writes);

public interface IPolicyStore
{
    PolicyConfiguration Read();
    void Write(PolicyConfiguration config);
    /// <summary>
    /// Applies an edit to the latest saved configuration and returns what was saved. Edits from the app, the CLI and
    /// other windows are serialised, so each changes only its own fields and none is lost.
    /// </summary>
    PolicyConfiguration Update(Func<PolicyConfiguration, PolicyConfiguration> edit);
    PolicyStatus? ReadStatus();
    void WriteStatus(PolicyStatus status);
}

/// <summary>Wait for this edit only. A newer save invalidates even a matching late report.</summary>
public static class PolicyConfirmation
{
    public static async Task<(PolicyStatus? Status, bool Superseded)> WaitAsync(IPolicyStore store,
        PolicyConfiguration saved, DateTimeOffset asked, TimeSpan timeout, CancellationToken cancellation = default)
    {
        var started = Stopwatch.GetTimestamp();
        var revision = saved.Revision();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var status = store.ReadStatus();
            if (store.Read().EditId != saved.EditId) return (null, true);
            if (status?.ConfigRevision == revision && status.UpdatedAt >= asked) return (status, false);
            var remaining = timeout - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero) return (null, false);
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(250, remaining.TotalMilliseconds)), cancellation)
                .ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Machine-wide policy in <c>HKLM\SOFTWARE\XpsManager\Policy</c>, writable only by Administrators and SYSTEM.
/// The configuration is one JSON value so a reader never sees half of an edit.
/// </summary>
public sealed class RegistryPolicyStore : IPolicyStore
{
    public const string KeyPath = @"SOFTWARE\XpsManager\Policy";

    static RegistryKey Machine() => RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    public PolicyConfiguration Read()
    {
        using var machine = Machine();
        using var key = machine.OpenSubKey(KeyPath);
        if (key?.GetValue("Configuration") is not string json) return PolicyConfiguration.Default;
        try { return PolicyConfiguration.FromJson(json); }
        catch (JsonException e) { throw new InvalidDataException("XPS Manager settings are unreadable. Save them again in the Automation tab.", e); }
    }

    public void Write(PolicyConfiguration config)
    {
        using var key = OpenWritableKey();
        key.SetValue("Configuration", config.Normalize().ToJson(), RegistryValueKind.String);
    }

    public PolicyConfiguration Update(Func<PolicyConfiguration, PolicyConfiguration> edit)
    {
        using var gate = new AdminMutex(@"Global\XpsManager.PolicyWrite.v1", TimeSpan.FromSeconds(10),
            "Another XPS Manager window or command is saving settings. Try again.");
        PolicyConfiguration current;
        try { current = Read(); }
        catch (InvalidDataException) { current = PolicyConfiguration.Default; } // Unreadable settings are replaced.
        var updated = edit(current).Normalize() with { EditId = Guid.NewGuid() };
        Write(updated);
        return updated;
    }

    public PolicyStatus? ReadStatus()
    {
        using var machine = Machine();
        using var key = machine.OpenSubKey(KeyPath);
        if (key?.GetValue("Status") is not string json) return null;
        try { return JsonSerializer.Deserialize<PolicyStatus>(json, PolicyConfiguration.JsonOptions); }
        catch (JsonException) { return null; }
    }

    public void WriteStatus(PolicyStatus status)
    {
        using var key = OpenWritableKey();
        key.SetValue("Status", JsonSerializer.Serialize(status, PolicyConfiguration.JsonOptions), RegistryValueKind.String);
    }

    static bool _secured;

    /// <summary>Opens the key for writing. Its access rules are set once per process (the installer also sets them).</summary>
    static RegistryKey OpenWritableKey()
    {
        using var machine = Machine();
        var key = machine.CreateSubKey(KeyPath);
        if (_secured) return key;
        try
        {
            var acl = new RegistrySecurity();
            acl.SetAccessRuleProtection(true, false);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            acl.SetOwner(admins);
            foreach (var sid in new[] { admins, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
                acl.AddAccessRule(new RegistryAccessRule(sid, RegistryRights.FullControl, InheritanceFlags.ContainerInherit,
                    PropagationFlags.None, AccessControlType.Allow));
            acl.AddAccessRule(new RegistryAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), RegistryRights.ReadKey,
                InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
            key.SetAccessControl(acl);
            _secured = true;
            return key;
        }
        catch { key.Dispose(); throw; }
    }

    /// <summary>Removes the v2 automatic-switching key, whose service no longer exists.</summary>
    public static void RemoveLegacy()
    {
        try
        {
            using var machine = Machine();
            machine.DeleteSubKeyTree(@"SOFTWARE\XpsManager\AutoSwitch", false);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
    }
}

/// <summary>In-memory store for tests and previews.</summary>
public sealed class MemoryPolicyStore(PolicyConfiguration? initial = null) : IPolicyStore
{
    volatile PolicyConfiguration _config = (initial ?? PolicyConfiguration.Default).Normalize();
    volatile PolicyStatus? _status;
    readonly object _gate = new();
    public PolicyConfiguration Read() => _config;
    public void Write(PolicyConfiguration config) => _config = config.Normalize();
    public PolicyConfiguration Update(Func<PolicyConfiguration, PolicyConfiguration> edit)
    {
        lock (_gate) return _config = edit(_config).Normalize() with { EditId = Guid.NewGuid() };
    }
    public PolicyStatus? ReadStatus() => _status;
    public void WriteStatus(PolicyStatus status) => _status = status;
}

public static class DellOptimizer
{
    /// <summary>Dell Optimizer's own power-mode sync fights XPS Manager's link, so the UI warns when it is installed.</summary>
    public static bool IsInstalled()
    {
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var uninstall = machine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var name in uninstall.GetSubKeyNames())
                {
                    using var item = uninstall.OpenSubKey(name);
                    if ((item?.GetValue("DisplayName") as string)?.Contains("Dell Optimizer", StringComparison.OrdinalIgnoreCase) == true) return true;
                }
            }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { }
        }
        return false;
    }
}

public static class PolicyEdits
{
    /// <summary>Reject stale user choices. Automatic repair only applies to stored configuration.</summary>
    public static void RequireExistingCurve(PolicyConfiguration config, FanSetting setting)
    {
        if (setting.Kind == FanSettingKind.Curve && config.FindCurve(setting.Curve) is null)
            throw new InvalidDataException("That fan curve is no longer available. Choose another curve.");
    }

    /// <summary>
    /// Applies a fan choice the way the user expects: with the link on, it becomes the current Windows mode's fan rule;
    /// otherwise it is the manual fan setting.
    /// </summary>
    public static (PolicyConfiguration Config, WindowsPowerMode? Scope) WithFan(PolicyConfiguration config, FanSetting setting, WindowsPowerMode? current)
    {
        RequireExistingCurve(config, setting);
        setting = setting.Normalize(config.Curves);
        if (config.LinkWindowsPowerMode && current is { } mode && config.Rules.TryGetValue(mode, out var rule))
        {
            var rules = config.Rules.ToDictionary(p => p.Key, p => p.Value);
            rules[mode] = rule with { Fan = setting };
            return (config with { Rules = rules }, mode);
        }
        return (config with { ManualFan = setting }, null);
    }
}

/// <summary>A machine-wide mutex that only Administrators and SYSTEM can open, for coordinating elevated writers.</summary>
internal sealed class AdminMutex : IDisposable
{
    readonly Mutex _mutex;

    public AdminMutex(string name, TimeSpan wait, string busyMessage)
    {
        var security = new MutexSecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        foreach (var sid in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid })
            security.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(sid, null), MutexRights.FullControl, AccessControlType.Allow));
        try { _mutex = MutexAcl.Create(false, name, out _, security); }
        catch (Exception e) when (e is WaitHandleCannotBeOpenedException)
        { throw new UnauthorizedAccessException("Cannot coordinate with other XPS Manager processes. Run as administrator.", e); }
        try
        {
            if (!_mutex.WaitOne(wait)) throw new IOException(busyMessage);
        }
        catch (AbandonedMutexException) { /* Acquired; the previous holder exited mid-edit and every edit re-reads. */ }
        catch { _mutex.Dispose(); throw; }
    }

    public void Dispose() { _mutex.ReleaseMutex(); _mutex.Dispose(); }
}
