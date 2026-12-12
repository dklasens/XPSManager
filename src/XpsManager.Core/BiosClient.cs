using System.Management;

namespace XpsManager.Core;

/// <summary>A single BIOS attribute as reported by the Dell WMI provider.</summary>
public sealed record BiosAttribute(
    string Name,
    string DisplayName,
    string CurrentValue,
    string DefaultValue,
    bool IsReadOnly,
    IReadOnlyList<string> PossibleValues,
    int? Min = null,
    int? Max = null);

public class BiosException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class BiosWriteException(string attribute, string value, int status)
    : BiosException($"BIOS rejected {attribute}={value}: {Describe(status)} (status {status})")
{
    public int Status { get; } = status;

    // Status codes documented for Dell's BIOSAttributeInterface.SetAttribute.
    static string Describe(int status) => status switch
    {
        1 => "failed",
        2 => "invalid parameter",
        3 => "access denied (BIOS password set?)",
        4 => "not supported",
        5 => "memory error",
        6 => "protocol error",
        _ => "unknown error",
    };
}

/// <summary>
/// Thin wrapper over Dell's BIOS attribute WMI interface (root\dcim\sysman\biosattributes).
/// Requires an elevated process. Only enumeration and integer attributes are surfaced.
/// </summary>
/// <remarks>
/// Enumerating attributes costs ~2 s (the provider walks all ~130 in firmware, even with a WHERE
/// clause), but fetching one by its key costs ~25 ms. Keys are cached in memory, and each fetched
/// instance is checked by name; a stale key triggers rediscovery.
/// </remarks>
public interface IBiosClient
{
    IDisposable EnterOperation();
    IReadOnlyDictionary<string, BiosAttribute> ReadAttributes(IEnumerable<string> names);
    void SetAttribute(string name, string value);
    bool IsAdminPasswordSet() => false;
}

public sealed class BiosClient : IBiosClient
{
    const string Namespace = @"root\dcim\sysman\biosattributes";
    const string SecurityNamespace = @"root\dcim\sysman\wmisecurity";
    const string EnumClass = "EnumerationAttribute";
    const string IntClass = "IntegerAttribute";

    readonly ManagementScope _scope = new(Namespace);
    Dictionary<string, AttributeKey> _keys = new(StringComparer.OrdinalIgnoreCase);
    bool _discovered;

    public BiosClient()
    {
        // Keep discovery in memory: elevated processes must not overwrite user-controlled cache paths.
        Wmi(_scope.Connect);
    }

    public IDisposable EnterOperation() => new BiosOperationGate();

    /// <summary>Discovers the supported charging and thermal attributes and refreshes their instance keys.</summary>
    IReadOnlyDictionary<string, BiosAttribute> DiscoverManagedAttributes()
    {
        var result = new Dictionary<string, BiosAttribute>(StringComparer.OrdinalIgnoreCase);
        var keys = new Dictionary<string, AttributeKey>(StringComparer.OrdinalIgnoreCase);

        foreach (var cls in new[] { EnumClass, IntClass })
        {
            var filter = cls == EnumClass
                ? $"AttributeName = '{PowerSettings.ChargeModeAttr}' OR AttributeName = '{PowerSettings.ThermalModeAttr}'"
                : $"AttributeName = '{PowerSettings.ChargeStartAttr}' OR AttributeName = '{PowerSettings.ChargeStopAttr}'";
            foreach (var mo in Query(cls, filter))
            {
                using (mo)
                {
                    var attr = ToAttribute(mo, cls);
                    result[attr.Name] = attr;
                    keys[attr.Name] = new AttributeKey(cls, (string)mo["InstanceName"]);
                }
            }
        }

        _keys = keys;
        _discovered = true;
        return result;
    }

    /// <summary>Reads just the named attributes, by key where possible (fast).</summary>
    public IReadOnlyDictionary<string, BiosAttribute> ReadAttributes(IEnumerable<string> names)
    {
        var result = new Dictionary<string, BiosAttribute>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            // A complete discovery already established that this optional attribute is absent.
            // Explicit refresh and resume use a new client. A known key that goes stale still re-probes.
            if (_discovered && !_keys.ContainsKey(name)) continue;
            if (TryReadByKey(name) is { } attr)
            {
                result[name] = attr;
                continue;
            }

            // Missing or stale key (e.g. first run, or a BIOS update renumbered instances).
            var all = DiscoverManagedAttributes();
            return names.Where(all.ContainsKey).ToDictionary(n => n, n => all[n], StringComparer.OrdinalIgnoreCase);
        }
        return result;
    }

    BiosAttribute? TryReadByKey(string name)
    {
        if (!_keys.TryGetValue(name, out var key))
            return null;

        var instance = key.InstanceName.Replace(@"\", @"\\").Replace("\"", "\\\"");
        var path = $"{key.ClassName}.InstanceName=\"{instance}\"";
        try
        {
            using var mo = new ManagementObject(_scope, new ManagementPath(path), null);
            PerformanceEvents.Log.ProviderCall("attribute");
            Wmi(mo.Get);
            var attr = ToAttribute(mo, key.ClassName);
            return string.Equals(attr.Name, name, StringComparison.OrdinalIgnoreCase) ? attr : null;
        }
        catch (BiosException e) when (e.InnerException is ManagementException { ErrorCode: ManagementStatus.NotFound })
        {
            return null;
        }
    }

    static BiosAttribute ToAttribute(ManagementBaseObject mo, string className) => className == IntClass
        ? new BiosAttribute(
            Name: (string)mo["AttributeName"],
            DisplayName: mo["DisplayName"] as string ?? "",
            CurrentValue: Convert.ToString(mo["CurrentValue"]) ?? "",
            DefaultValue: Convert.ToString(mo["DefaultValue"]) ?? "",
            IsReadOnly: Convert.ToInt32(mo["ReadOnly"]) != 0,
            PossibleValues: [],
            Min: Convert.ToInt32(mo["LowerBound"]),
            Max: Convert.ToInt32(mo["UpperBound"]))
        : new BiosAttribute(
            Name: (string)mo["AttributeName"],
            DisplayName: mo["DisplayName"] as string ?? "",
            CurrentValue: mo["CurrentValue"] as string ?? "",
            DefaultValue: mo["DefaultValue"] as string ?? "",
            IsReadOnly: Convert.ToInt32(mo["ReadOnly"]) != 0,
            PossibleValues: mo["PossibleValue"] as string[] ?? []);

    /// <summary>Writes one attribute. Assumes no BIOS admin password is set.</summary>
    public void SetAttribute(string name, string value)
    {
        if (name is not (PowerSettings.ChargeModeAttr or PowerSettings.ChargeStartAttr
            or PowerSettings.ChargeStopAttr or PowerSettings.ThermalModeAttr))
            throw new ArgumentException("Only battery charging and thermal management attributes can be written.", nameof(name));

        using var iface = Query("BIOSAttributeInterface").FirstOrDefault()
            ?? throw new BiosException("BIOSAttributeInterface instance not found.");
        using var inParams = iface.GetMethodParameters("SetAttribute");
        inParams["AttributeName"] = name;
        inParams["AttributeValue"] = value;
        inParams["SecType"] = 0u;
        inParams["SecHndCount"] = 0u;
        inParams["SecHandle"] = Array.Empty<byte>();

        var status = Wmi(() =>
        {
            PerformanceEvents.Log.ProviderCall("attribute-write");
            using var outParams = iface.InvokeMethod("SetAttribute", inParams, null);
            return Convert.ToInt32(outParams["Status"]);
        });
        if (status != 0)
            throw new BiosWriteException(name, value, status);
    }

    /// <summary>
    /// Checks Dell's agentless WMI security namespace for an active BIOS administrator password.
    /// Returns false when the namespace or class is absent so unsupported schemas never block reads.
    /// </summary>
    public bool IsAdminPasswordSet()
    {
        try
        {
            var securityScope = new ManagementScope(SecurityNamespace);
            securityScope.Connect();
            using var searcher = new ManagementObjectSearcher(securityScope, new ObjectQuery("SELECT NameId, IsPasswordSet FROM PasswordObject"));
            PerformanceEvents.Log.ProviderCall("password-state");
            using var results = searcher.Get();
            foreach (ManagementObject mo in results)
            {
                using (mo)
                {
                    var name = mo["NameId"] as string;
                    if (!string.Equals(name, "Admin", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(name, "AdminPwd", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var raw = mo["IsPasswordSet"];
                    if (raw is bool flag) return flag;
                    if (raw is not null && Convert.ToInt32(raw) != 0) return true;
                }
            }
        }
        catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            // Older or different Dell WMI layouts may not expose wmisecurity; fall back to normal write checks.
        }
        return false;
    }

    List<ManagementObject> Query(string className, string? filter = null) => Wmi(() =>
    {
        using var searcher = new ManagementObjectSearcher(_scope, new ObjectQuery($"SELECT * FROM {className}" + (filter is null ? "" : $" WHERE {filter}")));
        PerformanceEvents.Log.ProviderCall("attribute-query");
        using var results = searcher.Get();
        return results.Cast<ManagementObject>().ToList();
    });

    // Connect succeeds unelevated; access is only denied once instances are enumerated,
    // so every WMI touchpoint goes through this translation.
    static T Wmi<T>(Func<T> call)
    {
        try
        {
            return call();
        }
        catch (Exception e) when (e is UnauthorizedAccessException ||
                                  e is ManagementException { ErrorCode: ManagementStatus.AccessDenied })
        {
            throw new BiosException("Access denied to the Dell BIOS interface. Run as administrator.", e);
        }
        catch (ManagementException e) when (e.ErrorCode is ManagementStatus.InvalidNamespace or ManagementStatus.InvalidClass)
        {
            throw new BiosException("Dell BIOS WMI interface not found on this machine.", e);
        }
        catch (Exception e) when (e is ManagementException or System.Runtime.InteropServices.COMException)
        {
            throw new BiosException("The Dell BIOS provider could not complete the operation. Re-read settings before retrying. " + e.Message, e);
        }
    }

    static void Wmi(Action call) => Wmi(() => { call(); return 0; });
}
