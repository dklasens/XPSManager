using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace XpsManager.Core;

public enum WindowsPowerMode
{
    BestPowerEfficiency,
    Balanced,
    BestPerformance,
}

public interface IWindowsPowerModeClient
{
    WindowsPowerMode? Read();
    void Set(WindowsPowerMode mode);
}

/// <summary>
/// Reads and sets the Windows 10/11 Power Mode overlay (Best power efficiency / Balanced / Best performance)
/// via powrprof.dll. Restricted to System32 DLL search paths.
/// </summary>
public sealed class WindowsPowerModeClient : IWindowsPowerModeClient
{
    public static readonly Guid BestPowerEfficiencyGuid = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid BalancedOverlayGuid = Guid.Empty;
    public static readonly Guid BalancedSchemeGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid BestPerformanceGuid = new("ded574b5-45a0-4f42-8737-46345c09c238");

    public WindowsPowerMode? Read()
    {
        try
        {
            if (PowerGetEffectiveOverlayScheme(out var effective) == 0)
                return FromGuid(effective);
            if (PowerGetActualOverlayScheme(out var actual) == 0)
                return FromGuid(actual);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Older Windows builds without overlay APIs degrade cleanly.
        }
        return null;
    }

    public void Set(WindowsPowerMode mode)
    {
        var guid = ToGuid(mode);
        var status = PowerSetActiveOverlayScheme(guid);
        if (status != 0)
            throw new Win32Exception((int)status, $"Windows rejected power mode '{Label(mode)}' (error {status}).");
    }

    public static WindowsPowerMode? FromGuid(Guid guid)
    {
        if (guid == BestPowerEfficiencyGuid) return WindowsPowerMode.BestPowerEfficiency;
        if (guid == BestPerformanceGuid) return WindowsPowerMode.BestPerformance;
        if (guid == BalancedOverlayGuid || guid == BalancedSchemeGuid) return WindowsPowerMode.Balanced;
        return null;
    }

    public static Guid ToGuid(WindowsPowerMode mode) => mode switch
    {
        WindowsPowerMode.BestPowerEfficiency => BestPowerEfficiencyGuid,
        WindowsPowerMode.Balanced => BalancedOverlayGuid,
        WindowsPowerMode.BestPerformance => BestPerformanceGuid,
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    public static string Label(WindowsPowerMode? mode) => mode switch
    {
        WindowsPowerMode.BestPowerEfficiency => "Best power efficiency",
        WindowsPowerMode.Balanced => "Balanced",
        WindowsPowerMode.BestPerformance => "Best performance",
        _ => "Unavailable"
    };

    /// <summary>Maps a Dell BIOS ThermalManagement profile to the corresponding Windows Power Mode.</summary>
    public static WindowsPowerMode? ForThermalMode(string? thermalMode) => thermalMode?.ToLowerInvariant() switch
    {
        "ultraperformance" => WindowsPowerMode.BestPerformance,
        "optimized" => WindowsPowerMode.Balanced,
        "cool" => WindowsPowerMode.BestPowerEfficiency,
        "quiet" => WindowsPowerMode.BestPowerEfficiency,
        _ => null
    };

    /// <summary>Maps a Windows Power Mode back to a supported Dell BIOS ThermalManagement profile.</summary>
    public static string? ForWindowsPowerMode(
        WindowsPowerMode mode,
        IReadOnlyList<SettingOption> availableThermalModes,
        string preferredEfficiencyThermal = "Quiet")
    {
        string[] candidates = mode switch
        {
            WindowsPowerMode.BestPerformance => ["UltraPerformance", "Optimized"],
            WindowsPowerMode.Balanced => ["Optimized"],
            WindowsPowerMode.BestPowerEfficiency =>
                string.Equals(preferredEfficiencyThermal, "Cool", StringComparison.OrdinalIgnoreCase)
                    ? ["Cool", "Quiet"]
                    : ["Quiet", "Cool"],
            _ => []
        };

        foreach (var candidate in candidates)
        {
            var match = availableThermalModes.FirstOrDefault(o =>
                string.Equals(o.Value, candidate, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match.Value;
        }
        return null;
    }

    const string PreferenceKey = @"Software\XpsManager";
    const string LinkValueName = "LinkWindowsPowerMode";

    public static bool ReadLinkPreference()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PreferenceKey, writable: false);
            return key?.GetValue(LinkValueName) is int flag && flag != 0;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return false;
        }
    }

    public static void WriteLinkPreference(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(PreferenceKey, writable: true);
            key?.SetValue(LinkValueName, enabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Non-fatal: the toggle still applies for the current session.
        }
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll")]
    static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll")]
    static extern uint PowerGetActualOverlayScheme(out Guid actualOverlayGuid);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("powrprof.dll")]
    static extern uint PowerSetActiveOverlayScheme(Guid overlaySchemeGuid);
}
