# Technical notes

## Layout

| Project | Role |
| --- | --- |
| `src/XpsManager.Core` | Firmware access, policy, fan-curve engine, telemetry, updater. No UI. |
| `src/XpsManager.App` | `XpsManager.exe`: WPF window, tray icon, and the Windows service (`--service`). |
| `src/XpsManager.Cli` | `xpsm.exe`: status, charging, thermal, fan and link commands. |
| `tools/TelemetryChecks` | Hardware-free checks, render checks (`--render`), live sample (`--live`) and the fan bench (`--fan-bench`). |
| `tools/SensorChecks` | HWiNFO-referenced sensor validation used to choose the fan-curve temperature. |
| `installer` | WiX MSI: Program Files install, service, CLI on PATH. |

## Processes

```
XpsManagerService (LocalSystem, auto-start, MSI only)
  └─ PolicyEngine ── Windows power-mode notifications, AC/DC, resume, config changes
       ├─ thermal: PowerSettings.SetThermalMode (BIOS WMI)
       └─ FanCurveLoop → FanCurveEngine → FanController (Dell SMM via WMI)
XpsManager.exe (elevated UI + tray)
  ├─ edits HKLM policy, then sends service control 128 ("configuration changed")
  └─ hosts its own PolicyEngine only when the service is not running (portable copy)
```

All firmware operations, from the app, CLI and service, are serialised by the administrator/SYSTEM-only mutex `Global\XpsManager.BiosOperation.v1`.

## Policy

`PolicyConfiguration` is stored as one JSON value in `HKLM\SOFTWARE\XpsManager\Policy\Configuration`, which only Administrators and SYSTEM can write and Users can read. It holds:

- `LinkWindowsPowerMode`.
- `Rules`: a thermal profile and fan setting for each of Energy saver, Best power efficiency, Balanced and Best performance.
- `ManualFan`: used when the link is off.
- Curves, up to 8.
- `FanControlOnBattery`: on by default. The battery bench measured about 0.1 W; see [VALIDATION.md](VALIDATION.md).
- Loop intervals: 2 s on AC and 4 s on battery by default, clamped to 1–10 s.
- `AllowUnverifiedFanControl`.

`Normalize()` repairs anything invalid before use. Invalid curves are dropped, and references to unknown curves fall back to BIOS auto.

`PolicyEngine` is event driven. It does no periodic BIOS polling. Its triggers are:

- the Windows effective power mode notification (`PowerRegisterForEffectivePowerModeNotifications` v2)
- service power-setting notifications (AC/DC, Energy saver, display)
- resume and session unlock
- control 128 (configuration changed)

A 1.5 s debounce collapses bursts. An evaluation that would change nothing writes nothing.

Windows is the source of truth. The engine never changes the Windows power mode itself. In the window and tray, a thermal choice with the link on switches Windows to the mode mapped to that profile, and the engine then applies it. A profile that no mode maps to is applied directly until the next mode change. Dell firmware spells the top profile `UltraPerformance` or `Performance`, and `ResolveThermal` accepts either.

The engine writes its status (mode, applied profile, fan state, target, EC temperature, loop statistics, last error) to `Policy\Status` when something changes, never on a timer.

## Fan curves

`FanCurve`: 2–8 points over 35–89 °C and 3,000–6,800 RPM in 100 RPM steps. Temperatures strictly increase and speeds never fall. Speed is interpolated between points and held above the last one.

`FanCurveEngine` is a pure state machine, so all of its rules are unit-tested:

1. At ≥ 90 °C the engine restores BIOS control and latches until the reading falls to 84 °C.
2. Three consecutive missing or implausible readings (≤ 0 or ≥ 125 °C) restore BIOS control until a valid reading returns. Fixed speeds need the sensor too, because rule 1 depends on it.
3. Below the first point, the BIOS stays in control. In manual mode it hands back below *first point − 3 °C*.
4. Rising temperatures raise the speed immediately. Falling temperatures follow the curve as if 3 °C hotter, and the speed drops by at most 300 RPM per step.
5. Changes under 100 RPM are not written.

`FanCurveLoop` runs the engine on a timer only while a curve or fixed speed is active. With BIOS auto it reads nothing. Every exit path restores BIOS control: dispose, service stop or shutdown, a failed write (rolled back by `FanController`), and app crash handlers. After resume, `Reassert` re-enters manual mode, because the EC resets to automatic control on sleep.

Each step costs:

- one DDV `ThermalSensorInformation` call (`root\wmi`)
- an SMM write (`0x01a3`, `BH=0x83`) only when the target changes
- `0x34a3` once when entering manual mode, and `0x35a3` to restore

The loop records step durations and process CPU time. The Automation tab shows them, and `--fan-bench` measures them against RAPL package power.

Fan writes are limited to models in `FanSupport.VerifiedModels` (`DA14260`) unless `AllowUnverifiedFanControl` is set. Reads (RPM, temperatures) are allowed on any model that exposes them.

### Dell interfaces

- BIOS attributes: `root\dcim\sysman\biosattributes`. The writer accepts `PrimaryBattChargeCfg`, `CustomChargeStart`, `CustomChargeStop` and `ThermalManagement` only.
- Temperatures: `root\wmi::DDVWmiMethodFunction.ThermalSensorInformation` (5-byte records `[type, current, min, max, reserved]`, terminated by `0xFF`). The fallback is SMM `0x10a3`. Fan curves use type `0x00`, the EC CPU sensor.
- Fans: `root\dcim\sysman\diagnostics:LegacyDiags.Execute` with a fixed opcode allowlist. `0xfea3` is the signature, `0x02a3` and `0x04a3` read speed and nominal speed, `0x34a3` and `0x35a3` disable and enable automatic control, and `0x01a3` with `BH=0x83` sets a direct RPM within bounds.

## App

- **Single instance.** A second launch signals `Local\XpsManager.ShowWindow.v1`, so a window hidden in the tray reappears.
- **Window lifecycle.** The window is created on demand and destroyed when closed to the tray, so it stops polling and picks up theme changes.
- **Tray.** Windows Forms `NotifyIcon` with a themed menu, rebuilt each time it opens from the current Windows and firmware state.
- **Start with Windows.** A per-user scheduled task, *XPS Manager (tray)*, running at Highest with `--tray`. It is only offered for the MSI install in Program Files, and the MSI removes it on uninstall.
- **Theme.** `ThemeManager` loads `Tokens.xaml`, replaces the palette for dark, then loads `Controls.xaml`, so every `StaticResource` resolves to the active palette. It follows `AppsUseLightTheme` unless overridden.
- **Metrics.** PDH (`Energy Meter` RAPL, `Processor Information`, `GPU Engine`), Intel IGCL (`ControlLib.dll`) GPU clocks and throttle reasons, the battery IOCTL, `QueryDisplayConfig` (virtual-refresh aware) and `WmiMonitorBrightness`. Sampling pauses while the window is minimised or closed.
- **Updater.** Uses the GitHub `releases/latest` API. It selects `XpsManager-<v>-win-x64.msi` for installs and `XpsManager.exe` for portable copies, and downloads only from `github.com`.
  - Files go to `%ProgramData%\XpsManager\Updates`. This folder is created with an Administrators/SYSTEM-only ACL and refused if it is a reparse point or has another owner.
  - Each file is verified against `SHA256SUMS.txt`, and against the running build's Authenticode signer when the build is signed.
  - MSI installs then run `msiexec /i … /passive` and relaunch the app. Portable copies rename the running EXE, copy in the new one and restart.
- **Logs.** `%ProgramData%\XpsManager\Logs\xpsmanager.log` (512 KB, one rotation), plus the Application event log source *XPS Manager* registered by the MSI.
- **Opening URLs.** Links are handed to `explorer.exe` so the browser opens unelevated.

## Development checks

```powershell
dotnet build XpsManager.slnx -c Release -warnaserror
dotnet run --project tools/TelemetryChecks -c Release -- --render
dotnet run --project tools/TelemetryChecks -c Release -- --live
# elevated, on a validated model: 120 s baseline then 120 s with the Balanced curve
dotnet run --project tools/TelemetryChecks -c Release -- --fan-bench 120 Balanced 2
```

The checks cover:

- battery decoding and the estimator
- BIOS validation and failure paths
- fan controller rollback
- the DDV parser
- curve validation and interpolation
- every fan safety rule
- the loop host
- policy normalisation and JSON
- the policy engine against fake Windows, firmware and fans
- updater release selection and checksum parsing
- all four tabs rendered in light and dark at 600 and 560 DIPs
