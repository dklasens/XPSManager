using XpsManager.App;
using XpsManager.Core;

// Writable slider values keep preview bindings identical to production without touching the BIOS.
internal sealed class SettingsPreview
{
    public string AppVersion => "v" + typeof(MainViewModel).Assembly.GetName().Version!.ToString(3);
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
    public bool CanLinkWindowsPower { get; init; } = true;
    public bool CanEditFans { get; init; } = true;
    public bool LinkWindowsPowerMode { get; set; } = true;
    public required DeviceInfo Device { get; init; }
    public required TelemetryViewModel Live { get; init; }
    public string ActiveCharge { get; init; } = "";
    public string ActiveThermalSummary { get; init; } = "";
    public string ThermalDescription { get; init; } = "";
    public string ActiveFanSummary { get; init; } = "";
    public string FanRpmReadout { get; init; } = "";
    public string FanDescription { get; init; } = "";
    public string PendingCharge { get; init; } = "";
    public bool HasPendingCharge { get; init; }
    public string Status { get; init; } = "";
    public bool StatusIsError { get; init; }
    public bool CanRefresh { get; init; }
    public bool IsLoaded { get; init; }
    public bool CanApply { get; init; }
    public string ApplyLabel { get; init; } = "";
    public bool IsCustomCharge { get; init; }
    public int StartMin { get; init; }
    public int StartMax { get; init; }
    public int StopMin { get; init; }
    public int StopMax { get; init; }
    public double ChargeStart { get; set; }
    public double ChargeStop { get; set; }
    public bool IsCustomFan { get; init; }
    public int FanMinRpm { get; init; }
    public int FanMaxRpm { get; init; }
    public int FanRpmStep { get; init; }
    public double TargetFanRpm { get; set; }
    public string TargetFanRpmLabel { get; init; } = "";
    public string SelectedChargeDescription { get; init; } = "";
    public OptionViewModel[] ChargeOptions { get; init; } = [];
    public OptionViewModel[] ThermalOptions { get; init; } = [];
    public OptionViewModel[] FanOptions { get; init; } = [];
}
