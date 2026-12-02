using System.Management;
using System.Runtime.InteropServices;

namespace XpsManager.Core;

public sealed record DeviceInfo(string Model, string BiosVersion);

/// <param name="OnAc">Null when Windows can't tell.</param>
/// <param name="BatteryPercent">Null when there's no battery or it's unknown.</param>
/// <param name="WindowsEstimate">Windows' own time-left estimate; null on AC or while it's still calculating.</param>
public sealed record PowerStatus(bool? OnAc, int? BatteryPercent, TimeSpan? WindowsEstimate = null);

public static class SystemInfo
{
    /// <summary>Model and BIOS version, e.g. "XPS 14 DA14260" / "1.11.0". Readable without elevation.</summary>
    public static DeviceInfo Device()
    {
        try
        {
            using var cs = new ManagementObjectSearcher("SELECT Model FROM Win32_ComputerSystem");
            using var bios = new ManagementObjectSearcher("SELECT SMBIOSBIOSVersion FROM Win32_BIOS");
            var model = cs.Get().Cast<ManagementObject>().FirstOrDefault()?["Model"] as string;
            var version = bios.Get().Cast<ManagementObject>().FirstOrDefault()?["SMBIOSBIOSVersion"] as string;
            return new DeviceInfo(model ?? "Unknown model", version ?? "?");
        }
        catch (Exception e) when (e is ManagementException or COMException or UnauthorizedAccessException)
        {
            return new DeviceInfo("Unknown model", "?");
        }
    }

    public static PowerStatus Power()
    {
        if (!GetSystemPowerStatus(out var s))
            return new PowerStatus(null, null);
        bool? onAc = s.ACLineStatus switch { 1 => true, 0 => false, _ => null };
        int? percent = s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null;
        TimeSpan? estimate = s.BatteryLifeTime > 0 ? TimeSpan.FromSeconds(s.BatteryLifeTime) : null;
        return new PowerStatus(onAc, percent, estimate);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
