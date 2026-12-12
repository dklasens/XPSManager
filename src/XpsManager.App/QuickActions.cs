using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// The user-facing switches shared by the window and the tray menu. Windows is the source of truth:
/// with the link on, a thermal choice switches the Windows power mode whose rule applies it, and a fan choice
/// is saved as the current Windows mode's fan behaviour.
/// </summary>
public sealed class QuickActions(PolicyHost policy, IWindowsPowerModeClient windows)
{
    internal HardwareSession Hardware { get; init; } = new(windows);
    internal Lazy<Task<(DeviceInfo, bool)>> Identity { get; init; } =
        new(() => Task.Run(() => (SystemInfo.CurrentDevice, DellOptimizer.IsInstalled())));

    public PolicyHost Policy => policy;
    public IWindowsPowerModeClient Windows => windows;

    internal PowerSettings Settings => Hardware.Settings;

    /// <returns>A status line describing what happened.</returns>
    public string SetThermal(string thermal)
    {
        var config = policy.SafeRead();
        if (config.LinkWindowsPowerMode)
        {
            var state = windows.ReadState();
            if (config.ModeForThermal(thermal, state.Effective, state.OnAc) is { } mode)
            {
                if (mode != state.Effective && state.Effective != WindowsPowerMode.EnergySaver)
                {
                    windows.Set(mode);
                    // The policy host applies the thermal profile from the Windows notification; write it now too so
                    // the window shows the result immediately even if the notification is late.
                    Settings.SetThermalMode(thermal);
                    return $"Windows power mode: {WindowsPowerModeClient.Label(mode)} · Thermal: {PowerSettings.ThermalModeLabel(thermal)}";
                }
                Settings.SetThermalMode(thermal);
                return $"Thermal profile: {PowerSettings.ThermalModeLabel(thermal)}";
            }
            Settings.SetThermalMode(thermal);
            return $"Thermal profile: {PowerSettings.ThermalModeLabel(thermal)} until the next Windows power mode change (no mode is mapped to it).";
        }
        Settings.SetThermalMode(thermal);
        return $"Thermal profile: {PowerSettings.ThermalModeLabel(thermal)}";
    }

    public FanEdit SetFan(FanSetting setting)
    {
        var mode = windows.Read();
        WindowsPowerMode? scope = null;
        var saved = policy.Save(c =>
        {
            var (edited, s) = PolicyEdits.WithFan(c, setting, mode);
            scope = s;
            return edited;
        });
        return new FanEdit(saved, scope);
    }

    public string SetLink(bool linked)
    {
        policy.Save(c => c with { LinkWindowsPowerMode = linked });
        return linked ? "Following Windows power mode" : "Thermal profile set manually";
    }

    public string SetWindowsMode(WindowsPowerMode mode)
    {
        windows.Set(mode);
        return $"Windows power mode: {WindowsPowerModeClient.Label(mode)}";
    }

    /// <summary>The fan behaviour in force now, from the configuration and the current Windows mode.</summary>
    public FanSetting CurrentFanSetting()
    {
        var config = policy.SafeRead();
        return config.FanFor(windows.Read());
    }
}
