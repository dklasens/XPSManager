using System.Text;
using XpsManager.Core;

namespace XpsManager.App;

/// <summary>
/// A plain-text report for bug reports: versions, model, policy, sensors, fan probe and recent log lines.
/// Battery serial and PPID are deliberately left out.
/// </summary>
public static class Diagnostics
{
    public static string Build(PolicyHost policy)
    {
        var sb = new StringBuilder();
        void Line(string label, object? value) => sb.Append(label.PadRight(24)).AppendLine(value?.ToString() ?? "—");

        sb.AppendLine("XPS Manager diagnostics");
        sb.AppendLine(new string('=', 40));
        var device = SystemInfo.CurrentDevice;
        Line("App version", Updater.CurrentVersion.ToString(3));
        Line("Install", Updater.DetectInstallKind());
        Line("Windows", Environment.OSVersion.Version);
        Line("Model", device.Model);
        Line("System SKU", device.Sku);
        Line("BIOS", device.BiosVersion);
        Line("Fan model verified", FanSupport.IsVerified(device));
        Line("Service installed", policy.ServiceInstalled);
        Line("Service running", policy.ServiceRunning);
        Line("Policy runs in app", policy.RunsLocally);
        Line("Dell Optimizer", DellOptimizer.IsInstalled() ? "installed" : "not found");

        var windows = new WindowsPowerModeClient().ReadState();
        Line("Windows mode (now)", WindowsPowerModeClient.Label(windows.Effective));
        Line("Windows mode (AC)", WindowsPowerModeClient.Label(windows.PluggedIn));
        Line("Windows mode (DC)", WindowsPowerModeClient.Label(windows.OnBattery));
        Line("On AC", windows.OnAc);

        sb.AppendLine().AppendLine("Policy configuration");
        sb.AppendLine(policy.SafeRead().ToJson());
        sb.AppendLine().AppendLine("Policy status");
        sb.AppendLine(policy.Status is { } status ? System.Text.Json.JsonSerializer.Serialize(status, PolicyConfiguration.JsonOptions) : "none");

        sb.AppendLine().AppendLine("Thermal sensors");
        try
        {
            var thermal = ThermalSensors.Read();
            sb.AppendLine(thermal.IsSupported ? $"source {thermal.Source}" : thermal.Note);
            foreach (var s in thermal.Sensors) sb.AppendLine($"  {s.Label,-16} {s.Celsius,4} °C  type 0x{s.RawType:X2}");
        }
        catch (Exception e) { sb.AppendLine("error: " + e.Message); }

        sb.AppendLine().AppendLine("Fans");
        try
        {
            var fans = new FanController(new DellFanClient()).Read();
            sb.AppendLine(fans.IsSupported ? "supported" : fans.Note);
            foreach (var f in fans.Fans) sb.AppendLine($"  fan {f.Index}: {f.Rpm?.ToString() ?? "—"} RPM (nominal max {f.MaxNominalRpm?.ToString() ?? "—"})");
        }
        catch (Exception e) { sb.AppendLine("error: " + e.Message); }

        sb.AppendLine().AppendLine("Recent log");
        foreach (var line in AppLog.Tail(80)) sb.AppendLine(line);
        return sb.ToString();
    }
}
