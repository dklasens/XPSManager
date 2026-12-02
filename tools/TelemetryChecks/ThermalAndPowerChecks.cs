using XpsManager.Core;

internal static class ThermalAndPowerChecks
{
    public static void Run()
    {
        CheckThermalBiosControl();
        CheckWindowsPowerModeMapping();
        CheckDdvThermalParser();
        Console.WriteLine("PASS: thermal profiles, Windows power mode linking, and DDV temperature parser checks");
    }

    static void CheckThermalBiosControl()
    {
        var bios = new FakeThermalBios();
        var settings = new PowerSettings(bios);

        var initial = settings.Read();
        Check(initial.HasThermal && initial.ThermalMode == "UltraPerformance" && initial.AvailableThermalModes.Count == 4,
            "reads ThermalManagement options");

        // No-op when already set.
        bios.Writes.Clear();
        var same = settings.SetThermalMode("UltraPerformance");
        Check(same.ThermalMode == "UltraPerformance" && bios.Writes.Count == 0, "no-op when thermal mode already matches");

        // Switch to Quiet and verify write + readback.
        var quiet = settings.SetThermalMode("Quiet");
        Check(quiet.ThermalMode == "Quiet" && bios.Writes.SequenceEqual(["ThermalManagement=Quiet"]),
            "SetThermalMode writes and verifies ThermalManagement");
        Check(quiet.ChargeMode == "PrimAcUse", "SetThermalMode preserves battery charging mode");

        // Reject unsupported thermal value.
        Reject(() => settings.SetThermalMode("Overdrive"));

        // Reject writes when BIOS admin password is set.
        var locked = new FakeThermalBios { AdminPassword = true };
        Reject(() => new PowerSettings(locked).SetThermalMode("Cool"));
        Check(locked.Writes.Count == 0, "admin password blocks thermal writes");

        // Graceful degradation when ThermalManagement is absent.
        var noThermal = new FakeThermalBios { IncludeThermal = false };
        var degraded = new PowerSettings(noThermal).Read();
        Check(!degraded.HasThermal && degraded.ThermalMode is null && degraded.HasCharging,
            "missing ThermalManagement degrades cleanly");
        Reject(() => new PowerSettings(noThermal).SetThermalMode("Quiet"));
    }

    static void CheckWindowsPowerModeMapping()
    {
        Check(WindowsPowerModeClient.FromGuid(WindowsPowerModeClient.BestPerformanceGuid) == WindowsPowerMode.BestPerformance, "BestPerformance GUID");
        Check(WindowsPowerModeClient.FromGuid(WindowsPowerModeClient.BestPowerEfficiencyGuid) == WindowsPowerMode.BestPowerEfficiency, "BestPowerEfficiency GUID");
        Check(WindowsPowerModeClient.FromGuid(WindowsPowerModeClient.BalancedOverlayGuid) == WindowsPowerMode.Balanced, "Balanced empty GUID");
        Check(WindowsPowerModeClient.FromGuid(WindowsPowerModeClient.BalancedSchemeGuid) == WindowsPowerMode.Balanced, "Balanced scheme GUID");

        Check(WindowsPowerModeClient.ForThermalMode("UltraPerformance") == WindowsPowerMode.BestPerformance, "Ultra -> BestPerformance");
        Check(WindowsPowerModeClient.ForThermalMode("Optimized") == WindowsPowerMode.Balanced, "Optimized -> Balanced");
        Check(WindowsPowerModeClient.ForThermalMode("Cool") == WindowsPowerMode.BestPowerEfficiency, "Cool -> BestPowerEfficiency");
        Check(WindowsPowerModeClient.ForThermalMode("Quiet") == WindowsPowerMode.BestPowerEfficiency, "Quiet -> BestPowerEfficiency");

        SettingOption[] modes =
        [
            new("Optimized", "Optimized", ""),
            new("Cool", "Cool", ""),
            new("Quiet", "Quiet", ""),
            new("UltraPerformance", "Ultra", ""),
        ];
        Check(WindowsPowerModeClient.ForWindowsPowerMode(WindowsPowerMode.BestPerformance, modes) == "UltraPerformance", "BestPerformance -> Ultra");
        Check(WindowsPowerModeClient.ForWindowsPowerMode(WindowsPowerMode.Balanced, modes) == "Optimized", "Balanced -> Optimized");
        Check(WindowsPowerModeClient.ForWindowsPowerMode(WindowsPowerMode.BestPowerEfficiency, modes, "Quiet") == "Quiet", "Efficiency prefers Quiet by default");
        Check(WindowsPowerModeClient.ForWindowsPowerMode(WindowsPowerMode.BestPowerEfficiency, modes, "Cool") == "Cool", "Efficiency remembers Cool preference");
    }

    static void CheckDdvThermalParser()
    {
        // Real 41-byte DDV ThermalSensorInformation payload from XPS 14 DA14260 (BIOS 1.13.0).
        byte[] sample =
        [
            0x00, 0x3E, 0x00, 0x00, 0x00, // CPU (EC): 62 C
            0x33, 0x30, 0x00, 0x00, 0x00, // Zone 1: 48 C
            0x33, 0x2F, 0x00, 0x00, 0x00, // Zone 2: 47 C
            0x33, 0x35, 0x00, 0x00, 0x00, // Zone 3: 53 C (warm >= 50)
            0x33, 0x31, 0x00, 0x00, 0x00, // Zone 4: 49 C
            0x52, 0x32, 0x00, 0x00, 0x00, // Board / VR: 50 C
            0x44, 0x2A, 0x00, 0x00, 0x00, // Ambient: 42 C
            0x33, 0x24, 0x00, 0x00, 0x00, // Zone 5: 36 C
            0xFF
        ];

        var parsed = ThermalSensors.ParseDdvThermalBuffer(sample);
        Check(parsed.Count == 8, $"expected 8 DDV sensors, got {parsed.Count}");
        Check(parsed[0].Label == "CPU (EC)" && parsed[0].Celsius == 62 && !parsed[0].IsWarm, "CPU sensor parsed");
        Check(parsed[3].Label == "Zone 3" && parsed[3].Celsius == 53 && parsed[3].IsWarm, "Zone 3 warm flag");
        Check(parsed[5].Label == "Board / VR" && parsed[5].Celsius == 50, "Board / VR parsed");
        Check(parsed[6].Label == "Ambient" && parsed[6].Celsius == 42, "Ambient parsed");
        Check(parsed[7].Label == "Zone 5" && parsed[7].Celsius == 36, "Zone 5 parsed");

        // Truncation, early terminator, and out-of-range temperatures.
        byte[] edge =
        [
            0x00, 0x00, 0x00, 0x00, 0x00, // 0 C -> filtered
            0x00, 0x7F, 0x00, 0x00, 0x00, // 127 C -> filtered
            0x00, 0x58, 0x00, 0x00, 0x00, // 88 C -> valid & warm
            0xFF, 0x00, 0x30, 0x00, 0x00  // after terminator -> ignored
        ];
        var edgeParsed = ThermalSensors.ParseDdvThermalBuffer(edge);
        Check(edgeParsed.Count == 1 && edgeParsed[0].Celsius == 88 && edgeParsed[0].IsWarm, "edge filtering and terminator");
        Check(ThermalSensors.ParseDdvThermalBuffer([0x00, 0x30]).Count == 0, "truncated record ignored");
    }

    static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAILED: " + name);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is BiosException or ArgumentException) { return; }
        throw new Exception("FAILED: expected rejection did not occur");
    }

    sealed class FakeThermalBios : IBiosClient
    {
        string _thermal = "UltraPerformance";
        public bool AdminPassword { get; init; }
        public bool IncludeThermal { get; init; } = true;
        public List<string> Writes { get; } = [];

        public IDisposable EnterOperation() => new Scope();
        public bool IsAdminPasswordSet() => AdminPassword;

        public IReadOnlyDictionary<string, BiosAttribute> ReadAttributes(IEnumerable<string> names)
        {
            var dict = new Dictionary<string, BiosAttribute>(StringComparer.OrdinalIgnoreCase)
            {
                [PowerSettings.ChargeModeAttr] = new(PowerSettings.ChargeModeAttr, "Battery Configuration", "PrimAcUse", "Adaptive", false,
                    ["Adaptive", "Standard", "Express", "PrimAcUse", "Custom"]),
                [PowerSettings.ChargeStartAttr] = new(PowerSettings.ChargeStartAttr, "Custom Charge Start", "50", "50", false, [], 50, 95),
                [PowerSettings.ChargeStopAttr] = new(PowerSettings.ChargeStopAttr, "Custom Charge Stop", "80", "90", false, [], 55, 100),
            };
            if (IncludeThermal)
            {
                dict[PowerSettings.ThermalModeAttr] = new(PowerSettings.ThermalModeAttr, "Thermal Management", _thermal, "Optimized", false,
                    ["Optimized", "Cool", "Quiet", "UltraPerformance"]);
            }
            return names.Where(dict.ContainsKey).ToDictionary(n => n, n => dict[n], StringComparer.OrdinalIgnoreCase);
        }

        public void SetAttribute(string name, string value)
        {
            Writes.Add($"{name}={value}");
            if (name == PowerSettings.ThermalModeAttr) _thermal = value;
        }

        sealed class Scope : IDisposable { public void Dispose() { } }
    }
}
