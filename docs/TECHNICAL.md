# Charging & thermal controls

The WPF app and optional CLI use Dell’s agentless BIOS WMI provider in `root\dcim\sysman\biosattributes`. The firmware write boundary accepts four attribute names.

| Attribute | Purpose |
| --- | --- |
| `PrimaryBattChargeCfg` | Battery charging policy, including `PrimAcUse` and `Express`. |
| `CustomChargeStart` | Lower threshold, in percent, when Custom is active. |
| `CustomChargeStop` | Upper threshold, in percent, when Custom is active. |
| `ThermalManagement` | Dell BIOS thermal profile (`Optimized`, `Cool`, `Quiet`, `UltraPerformance`). |

`PowerSettings.Read` discovers the available charging modes, thermal profiles, supported threshold ranges and read-only state. It probes Dell’s BIOS admin-password indicator when the firmware exposes it. Attribute keys stay in process memory. When optional thresholds or thermal profiles are missing, the app still manages the advertised modes.

`PowerSettings.Apply` acquires the cross-process mutex, reads the latest firmware state, and preserves values the caller did not edit. It validates the selected mode, threshold ranges and minimum five-point gap. It switches to Custom before threshold writes and orders changes to preserve the gap between writes. It then reads the settings back. `PowerSettings.SetThermalMode` writes and verifies `ThermalManagement` immediately under the same mutex without disturbing pending charging edits.

When **Link Windows power mode** is enabled (stored as a single `REG_DWORD` under `HKCU\Software\XpsManager`), XPS Manager synchronises Dell `ThermalManagement` with Windows Power Mode overlays (`powrprof.dll`, `System32`-pinned): `Ultra` ↔ `Best performance`, `Optimized` ↔ `Balanced`, and `Cool`/`Quiet` ↔ `Best power efficiency`.

The window reads battery status, EC temperatures (`root\wmi::DDVWmiMethodFunction.ThermalSensorInformation`, with Dell SMM `0x10a3` fallback), charge information, and fan RPM while visible. Closing it ends the process. The published EXE includes its runtime. Dell firmware enforces the charging and thermal policies after exit; **Custom** manual fan speed also remains in EC runtime state until you select **Auto**, sleep, or restart.

## Fan speed controls

Fan speed control uses Dell's built-in ACPI-WMI diagnostic interface (`root\dcim\sysman\diagnostics`, class `LegacyDiags`, method `Execute`) with no third-party kernel driver. Access is serialized by the same cross-process mutex (`Global\XpsManager.BiosOperation.v1`) and restricted to a fixed SMM opcode allowlist:

- `0xfea3`: verify the `DIAG`/`DELL` signature before issuing any fan command.
- `0x02a3` / `0x04a3`: read current fan RPM and nominal speed across discovered fan channels.
- `0x34a3` + `0x01a3` (`BH = 0x83`, `BL = fanIndex`, `ECX = targetRpm`, clamped to `3,000–6,800 RPM`): switch to **Custom** direct-RPM control on all discovered fans, automatically rolling back via `0x35a3` if any fan write fails.
- `0x35a3`: restore **Auto** (BIOS automatic fan control), always issued when **Auto** is selected.

## CLI

Run the optional portable CLI in an administrator terminal. JSON output is also available for status, successful changes and errors.

```powershell
.\xpsm.exe status --json
.\xpsm.exe charge PrimAcUse
.\xpsm.exe charge Express
.\xpsm.exe charge Custom 50 80 --json
.\xpsm.exe thermal UltraPerformance --link
.\xpsm.exe fan 5500
.\xpsm.exe fan max
.\xpsm.exe fan auto --json
```

The output lists the modes advertised by the machine. Charging writes use the same verification path as the GUI. Removed profile, sync and timer commands are rejected before connecting to the BIOS.

## Development checks

```powershell
dotnet build XpsManager.slnx -c Release -warnaserror
dotnet run --project tools/TelemetryChecks -c Release -- --render
```

The checks use simulated firmware for writes and exercise the charging and battery-details layouts. The standalone packaging script builds and checks the portable downloads. [Release checks](RELEASE-READINESS.md)
