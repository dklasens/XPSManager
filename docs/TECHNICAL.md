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

Normal event bursts share a 1.5 s debounce. On resume the callback immediately invalidates the old fan generation and queues a forced evaluation after 75 ms. This short window combines duplicate wake signals. The worker reads current power and configuration before commanding fans, then checks the thermal profile. If battery control is disabled and the power source is unknown, the BIOS retains control while the host retries.

Windows is the source of truth. The engine never changes the Windows power mode itself. In the window and tray, a thermal choice with the link on switches Windows to the mode mapped to that profile, and the engine then applies it. A profile that no mode maps to is applied directly until the next mode change. Dell firmware spells the top profile `UltraPerformance` or `Performance`, and `ResolveThermal` accepts either.

The engine writes its status (mode, applied profile, fan state, target, EC temperature, loop statistics, last error) to `Policy\Status` when something changes, never on a timer.

## Fan curves

`FanCurve`: 2–8 points over 35–89 °C and 3,000–8,200 RPM in 100 RPM steps. Temperatures strictly increase and speeds never fall. Speed is interpolated between points and held above the last one.

`FanCurveEngine` is a pure state machine, so all of its rules are unit-tested:

1. At ≥ 90 °C the fans run at full speed (8,200 RPM), overriding the curve or fixed speed, and stay there until the reading falls to 84 °C; the curve then eases down. Until v3.1.1 this rule handed control back to the BIOS, but the BIOS's own fan behaviour follows the Dell thermal profile and could run the fans slower than the curve while the CPU sat near 90 °C, so the curve never resumed.
2. Three consecutive missing or implausible readings (≤ 0 or ≥ 125 °C) restore BIOS control until a valid reading returns. Fixed speeds need the sensor too, because rule 1 depends on it.
3. Below the first point, the BIOS stays in control. In manual mode it hands back below *first point − 3 °C*.
4. Rising temperatures raise the speed immediately. Falling temperatures follow the curve as if 3 °C hotter, and the speed drops by at most 300 RPM per step.
5. Changes under 100 RPM are not written.

`FanCurveLoop` runs the engine on a one-shot timer, rescheduled after each step, only while a curve or fixed speed is active or a handback is unconfirmed. With BIOS auto it reads nothing. The temperature is read on a worker with a 5 s deadline; a late read counts as missing and no second read starts while one is outstanding, so a stalled provider advances rule 2 instead of blocking the loop. Firmware WMI calls also carry a 10 s timeout.

The host requires confirmation of BIOS control. If a restore fails or a speed write leaves firmware state uncertain, the engine enters `HandbackPending`. Each step retries the restore with an interval doubling up to 30 s. The status shows the state and the error. Dispose, service stop and app exit issue the restore too. Outstanding retries survive a wake.

Exactly one process writes fan speeds: the holder of `FanOwnership` (`Global\XpsManager.FanOwner.v1`), held by a dedicated thread because a mutex belongs to the thread that took it. The service takes it at start with `askCurrentOwner`, which sets `Global\XpsManager.ReleaseFans.v1`; an app hosting the engine itself responds by disposing its engine (returning the fans to the BIOS) and releasing ownership, and the service waits up to 10 s, then retries every minute. The app also checks the service every 15 s, so it takes over when the service stops. `PolicyEngine` evaluates the fan rule even when the thermal profile write fails, and retries failed evaluations with a back-off from 15 s to 5 minutes.

Configuration edits go through `IPolicyStore.Update`, which re-reads the saved configuration under `Global\XpsManager.PolicyWrite.v1` and applies one edit to it. Each save has a fresh `EditId` in its revision. Status publication waits for the evaluation to finish and takes the fan state, statistics and ownership from one completed step. The UI and CLI compare the revision, mode and effective setting. A saved request can still be pending, overridden for safety, inactive, unavailable, deferred to the BIOS or rejected.

`PolicyConfirmation` uses elapsed time for its timeout and ignores reports that predate the request. A superseding edit ends the wait. Closing a view cancels that view's wait while any write in progress finishes. `FanError` distinguishes a failed fan command from a thermal error in the overall `LastError`. When no host acknowledges a CLI request for BIOS auto, the CLI must acquire fan ownership and recheck the edit before the one-shot handback. It holds ownership until the operation finishes.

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
- **Window lifecycle.** The window is created on demand and destroyed when closed to the tray, so it stops polling. It opens at 600 × 720 DIPs, remembers its size and position, and is clamped to the work area.
- **Quick panel.** The flyout uses Home's commands without constructing Automation or Settings. It shares basic telemetry and cached readings with the main window. Only the visible main window runs the two-second fan poll. The panel body scrolls above a fixed footer.
- **Commit model.** Discrete choices write when picked. Each Home section binds to a `SectionState` (Writing… → Verified in BIOS · time, or a failure); errors, warnings and updates are `Notice`s shown as one `InfoBar` area under the tabs. Only custom charge limits have an explicit Apply.
- **Tray.** The Windows Forms menu uses the last snapshot, with firmware reads and commands serialised off the dispatcher by `HardwareSession`. The window, menu and flyout share in-flight reads. A fresh snapshot is reusable for two seconds. F5 and resume invalidate discovery.
- **Start with Windows.** The Settings tab checks the per-user *XPS Manager (tray)* scheduled task on demand. Queries and changes run on a worker with a 15-second timeout per command and concurrent output draining. The task runs at Highest with `--tray`. It is only offered for the MSI install in Program Files, and the MSI removes it on uninstall.
- **Theme.** Colours live in `Themes/Palette.Light.xaml` and `Palette.Dark.xaml` (same keys, from the XPS Manager design system's `tokens.json`); `Tokens.xaml` holds type, sizes and the mark; `Controls.xaml` the styles. Every brush is a `DynamicResource`, so `ThemeManager` swaps only the palette dictionary and open windows keep their state. Elements that paint themselves (curve editor, title bar) listen to `ThemeManager.Changed`. It follows `AppsUseLightTheme` unless overridden.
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
- all four tabs and the quick panel rendered in light and dark at 600 and 560 DIPs; Home and Monitor must fit the 600 × 720 window without scrolling
