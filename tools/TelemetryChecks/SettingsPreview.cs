using System.Collections.ObjectModel;
using XpsManager.App;
using XpsManager.Core;

// Hardware-free stand-ins with the same bindable members as the production view models, for render checks.

internal sealed class SettingsPreview
{
    // Kept for measuring the same fixture with the v3.1.2 assemblies.
    public string AppVersion => "XPS Manager " + Updater.DisplayVersion(Updater.CurrentVersion);
    public string HostSummary { get; init; } = "SERVICE ON";
    public bool HostIsService { get; init; } = true;
    public string HostDetail { get; init; } = "Automation runs in the XPS Manager background service.";
    public bool AdminPasswordSet { get; init; }
    public bool HasCharging { get; init; } = true;
    public bool HasCustomThresholds { get; init; } = true;
    public bool ChargingMissing => !HasCharging;
    public bool HasThermal { get; init; } = true;
    public bool ThermalMissing => !HasThermal;
    public bool HasFans { get; init; } = true;
    public bool FansMissing => !HasFans;
    public string FansMissingNote { get; init; } = "";
    public bool CanEditCharging { get; init; } = true;
    public bool CanEditThermal { get; init; } = true;
    public bool CanEditFans { get; init; } = true;
    public bool IsFollowingWindows { get; init; }
    public bool ShowThermalChoices => HasThermal && !IsFollowingWindows;
    public bool ShowThermalFollowing => HasThermal && IsFollowingWindows;
    public string ThermalFollowingText { get; init; } = "";
    public RelayCommand ShowAutomation { get; } = new(() => { });
    public required DeviceInfo Device { get; init; }
    public required TelemetryViewModel Live { get; init; }
    public UpdatesPreview Updates { get; init; } = new();
    public AutomationPreview Automation { get; init; } = new();
    public AppPreview AppTab { get; init; } = new();
    public ObservableCollection<Notice> Notices { get; init; } = [];
    public bool HasNotices => Notices.Count > 0;
    public SectionState ChargeState { get; } = new();
    public SectionState ThermalState { get; } = new();
    public SectionState FanState { get; } = new();
    public string ActiveCharge { get; init; } = "";
    public string ActiveThermalSummary { get; init; } = "";
    public string ThermalDescription { get; init; } = "";
    public string ActiveFanProfile { get; set; } = "Curve “Balanced”";
    public string ActiveFanSummary => $"{ActiveFanProfile} · {FanRpmReadout}";
    public string FanRpmReadout { get; set; } = "";
    public string FanDescription { get; init; } = "";
    public bool IsCustomCharge { get; init; }
    public bool CanApplyCustom { get; init; }
    public string ApplyCustomLabel { get; init; } = "";
    public int StartMin { get; init; }
    public int StartMax { get; init; }
    public int StopMin { get; init; }
    public int StopMax { get; init; }
    public double ChargeStart { get; set; }
    public double ChargeStop { get; set; }
    public bool IsFixedFan { get; init; }
    public bool IsCurveFan { get; init; }
    public ObservableCollection<string> CurveNames { get; init; } = [];
    public string? SelectedCurve { get; set; }
    public int FanMinRpm { get; init; } = FanController.MinTargetRpm;
    public int FanMaxRpm { get; init; } = FanController.MaxTargetRpm;
    public int FanRpmStep { get; init; } = FanController.TargetRpmStep;
    public double TargetFanRpm { get; set; } = 5000;
    public string TargetFanRpmLabel { get; init; } = "";
    public string SelectedChargeDescription { get; init; } = "";
    public OptionViewModel[] ChargeOptions { get; init; } = [];
    public OptionViewModel[] ThermalOptions { get; init; } = [];
    public OptionViewModel[] FanOptions { get; init; } = [];
}

internal sealed class UpdatesPreview
{
    public bool HasUpdate { get; init; }
    public string UpdateTitle { get; init; } = "";
    public string Status { get; init; } = "";
    public bool CanInstall { get; init; } = true;
    public bool CanCheck { get; init; } = true;
    public bool AutoCheck { get; set; } = true;
}

internal sealed class RulePreview
{
    public required string Label { get; init; }
    public bool IsCurrent { get; init; }
    public ObservableCollection<ThermalChoice> ThermalChoices { get; init; } = [];
    public ObservableCollection<FanChoice> FanChoices { get; init; } = [];
    public ThermalChoice? Thermal { get; set; }
    public FanChoice? Fan { get; set; }
}

internal sealed class AutomationPreview
{
    public bool OptimizerInstalled { get; init; }
    public bool Link { get; set; } = true;
    public string LinkDescription { get; init; } = "Windows is in charge. Each Windows power mode applies the thermal profile and fans you choose here. Home shows the result.";
    public string WindowsSources { get; init; } = "Windows uses Best performance when plugged in and Best power efficiency on battery.";
    public RulePreview[] Rules { get; init; } = [];
    public string HostText { get; init; } = "The XPS Manager service applies these rules in the background, even when this window is closed.";
    public bool FanControlAvailable { get; init; } = true;
    public bool FanControlUnavailable => !FanControlAvailable;
    public string FanUnavailableNote { get; init; } = "";
    public bool CanAddCurve { get; init; } = true;
    public bool CanDelete { get; init; } = true;
    public bool CanReset { get; init; } = true;
    public bool IsDirty { get; init; } = true;
    public ObservableCollection<string> CurveNames { get; init; } = [];
    public string? SelectedCurve { get; set; }
    public string EditName { get; set; } = "";
    public IReadOnlyList<FanCurvePoint> EditPoints { get; set; } = [];
    public int? LiveTemp { get; init; }
    public int? LiveRpm { get; init; }
    public int? EditorLiveRpm => LiveRpm; // The preview edits the running curve.
    public string PointsSummary => string.Join("  ·  ", EditPoints.Select(p => $"{p.TempC}°→{p.Rpm / 1000.0:0.0}k"));
    public string CurveMessage { get; init; } = "";
    public bool CurveMessageIsError { get; init; }
    public string LoopText { get; init; } = "";
    public string LoopCost { get; init; } = "";
    public bool FanControlOnBattery { get; set; } = true;
    public double IntervalSeconds { get; set; } = 2;
    public double BatteryIntervalSeconds { get; set; } = 4;
    public string Status { get; init; } = "";
    public bool StatusIsError { get; init; }
}

internal sealed class AppPreview
{
    public bool IsActive => false;
    public TelemetryViewModel? Live { get; init; }
    public DeviceInfo? Device { get; init; }
    public string BiosVersion { get; init; } = "1.13.0";
    public string AutomationHost { get; init; } = "Background service";
    public string FanControlModel { get; init; } = "Validated model";
    public bool TrayQuickPanel { get; set; } = true;
    public UpdatesPreview Updates { get; init; } = new() { Status = "XPS Manager v3.2 is up to date." };
    public string Version { get; init; } = "v3.2";
    public string InstallText { get; init; } = "Installed with the MSI. Updates install the next MSI and restart XPS Manager.";
    public bool ThemeSystem { get; set; } = true;
    public bool ThemeLight { get; set; }
    public bool ThemeDark { get; set; }
    public bool KeepInTray { get; set; } = true;
    public bool StartupSupported { get; init; } = true;
    public string StartupNote { get; init; } = "Starts XPS Manager in the notification area when you sign in, without a UAC prompt.";
    public bool StartWithWindows { get; set; } = true;
    public bool AllowUnverifiedFans { get; set; }
    public bool ShowUnverifiedOption { get; init; }
    public string Status { get; init; } = "";
    public bool StatusIsError { get; init; }
}
