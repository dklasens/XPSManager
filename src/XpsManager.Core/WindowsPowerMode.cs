using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace XpsManager.Core;

/// <summary>The Windows 11 power mode (Settings › System › Power › Power mode), plus Energy saver.</summary>
public enum WindowsPowerMode
{
    EnergySaver,
    BestPowerEfficiency,
    Balanced,
    BestPerformance,
}

/// <param name="Effective">The mode in force now. Energy saver overrides the selected mode.</param>
/// <param name="PluggedIn">The mode Windows applies on AC ("Plugged in").</param>
/// <param name="OnBattery">The mode Windows applies on battery ("On battery").</param>
public sealed record WindowsPowerState(WindowsPowerMode? Effective, WindowsPowerMode? PluggedIn, WindowsPowerMode? OnBattery, bool? OnAc);

public interface IWindowsPowerModeClient
{
    WindowsPowerMode? Read();
    WindowsPowerState ReadState();
    /// <summary>Selects a power mode for the current power source. Energy saver cannot be selected here.</summary>
    void Set(WindowsPowerMode mode);
}

/// <summary>
/// Reads and sets the Windows power mode overlay through powrprof.dll (System32 only).
/// Windows remains the source of truth: XPS Manager follows it and only changes it when the user asks.
/// </summary>
public sealed class WindowsPowerModeClient : IWindowsPowerModeClient
{
    public static readonly Guid BestPowerEfficiencyGuid = new("961cc777-2547-4f9d-8174-7d86181b8a7a");
    public static readonly Guid BalancedOverlayGuid = Guid.Empty;
    public static readonly Guid BalancedSchemeGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid BetterPerformanceGuid = new("3af9b8d9-7c97-431d-ad78-34a8bfea439f");
    public static readonly Guid BestPerformanceGuid = new("ded574b5-45a0-4f42-8737-46345c09c238");

    const string SchemesKey = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";

    public WindowsPowerMode? Read()
    {
        if (SystemInfo.Power().EnergySaver) return WindowsPowerMode.EnergySaver;
        try
        {
            if (PowerGetEffectiveOverlayScheme(out var effective) == 0)
                return FromGuid(effective);
            if (PowerGetActualOverlayScheme(out var actual) == 0)
                return FromGuid(actual);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            // Windows builds without overlay APIs degrade cleanly.
        }
        return null;
    }

    public WindowsPowerState ReadState()
    {
        WindowsPowerMode? ac = null, dc = null;
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = machine.OpenSubKey(SchemesKey);
            ac = Parse(key?.GetValue("ActiveOverlayAcPowerScheme") as string);
            dc = Parse(key?.GetValue("ActiveOverlayDcPowerScheme") as string);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Per-source modes are informational; the effective mode is what the policy follows.
        }
        return new WindowsPowerState(Read(), ac, dc, SystemInfo.Power().OnAc);

        static WindowsPowerMode? Parse(string? value) => Guid.TryParse(value, out var g) ? FromGuid(g) : null;
    }

    public void Set(WindowsPowerMode mode)
    {
        if (mode == WindowsPowerMode.EnergySaver)
            throw new ArgumentException("Energy saver is controlled by Windows, not by a power mode.", nameof(mode));
        var status = PowerSetActiveOverlayScheme(ToGuid(mode));
        if (status != 0)
            throw new Win32Exception((int)status, $"Windows rejected power mode '{Label(mode)}' (error {status}).");
    }

    public static WindowsPowerMode? FromGuid(Guid guid)
    {
        if (guid == BestPowerEfficiencyGuid) return WindowsPowerMode.BestPowerEfficiency;
        if (guid == BestPerformanceGuid) return WindowsPowerMode.BestPerformance;
        // "Better performance" is the Windows 10 middle step; Windows 11 shows it as Balanced.
        if (guid == BalancedOverlayGuid || guid == BalancedSchemeGuid || guid == BetterPerformanceGuid) return WindowsPowerMode.Balanced;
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
        WindowsPowerMode.EnergySaver => "Energy saver",
        WindowsPowerMode.BestPowerEfficiency => "Best power efficiency",
        WindowsPowerMode.Balanced => "Balanced",
        WindowsPowerMode.BestPerformance => "Best performance",
        _ => "Unavailable"
    };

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
