# Version 3 validation

Hardware-free checks run in CI on every push (`tools/TelemetryChecks`). The checks below need a real laptop and are recorded here per release. Use a validated model (XPS 14 DA14260) for anything that writes fans.

## Automated (CI)

- [x] Fan curve validation, interpolation, presets
- [x] Fan safety state machine: hysteresis, ramp-down limit, critical latch (90/84 °C), sensor loss (3 reads), resume re-assert
- [x] Fan loop host: no polling with BIOS auto, restore on dispose, failed-write handback
- [x] Policy normalisation, JSON round trip, thermal spelling aliases, linked/unlinked fan edits
- [x] Policy engine against fake Windows/firmware/fans: mode changes, AC/DC, battery fallback, unsupported profiles, no fan hardware
- [x] Updater: version parsing, asset selection, GitHub-only URLs, checksum parsing
- [x] Render: all four tabs, light and dark, 600 and 560 DIPs (Controls and Metrics fit without scrolling)

## On-device checks for 3.0.0

Record date, BIOS version and result for each.

**Install and service**
- [x] A clean MSI install starts *XpsManager Service* (automatic) and adds `xpsm` to PATH.
- [ ] Upgrading a v2.2.0 MSI install preserves nothing stale: the old AutoSwitch key is removed and the new service runs.
- [ ] Uninstalling stops the service, fans return to BIOS auto, and the sign-in task is removed. (Service and files removal verified 2026-12-02; fan handback and task removal still to check with a curve and the task active.)

**Windows link**
- [ ] With the link on and the default mapping, unplug and plug in: Quiet on battery, Ultra on AC, within ~2 s.
- [ ] A Windows power mode change in Settings applies the mapped profile.
- [ ] Energy saver on applies its row.
- [ ] Choosing Ultra in the app while on battery switches Windows to Best performance.

**Fan curves**
- [ ] The Balanced curve under load: fans follow the curve, and the speed falls gradually when load stops.
- [ ] Below the first point, fans return to BIOS auto, including fan stop.
- [ ] Sleep and resume: the curve is reapplied within one interval.
- [ ] Stop the service from `services.msc` while a curve is running: fans return to BIOS auto.
- [ ] Kill the app (portable, no service) while it hosts a curve: within the next sleep or restart the EC resets. Note the observed behaviour until then.

**Polling cost**
- [x] Run `--fan-bench 120 Balanced 2` on AC, and again on battery. Record the step median/p95, process CPU and the package power difference. Decided 2026-12-02: *Use curves on battery* is on by default (about 0.1 W measured).

**Tray, theme, updates**
- [ ] Start with Windows starts the tray without UAC after sign-in, and the window opens from the tray.
- [ ] Each theme (match Windows, light, dark) renders correctly, and switching Windows dark mode recreates the window.
- [ ] Update from a test release, for both the MSI and the portable copy: the checksum is verified, the update installs, and the app relaunches.

## Results

| Date | Check | Result |
| --- | --- | --- |
| 2026-12-02 | `--fan-bench 120 Balanced 2`, AC, BIOS 1.13.0 | EC CPU 50–52 °C stayed below the curve start (52 °C), so the BIOS kept control: 1 write (restore). Step median 69 ms, p95 78 ms, max 162 ms; process CPU 1.1% of one core (includes the bench's own 1 s power sampling). Package power 6.53 W baseline vs 5.95 W loop: no measurable cost. Fans returned to BIOS. |
| 2026-12-02 | `--fan-bench 120 Turbo 2`, AC, BIOS 1.13.0 | Entered manual mode and followed the curve as EC CPU rose 52→64 °C: 18 writes, no errors. Step median 69 ms, p95 108 ms (writes add ~40 ms), max 114 ms; process CPU 0.9%. Package power 6.32 W → 9.94 W, but EC temperature rose with it, so the system was busier during the phase; the loop's own CPU and step time did not change. Fans returned to BIOS on exit. RPM readback not captured. |
| 2026-12-02 | `--fan-bench 120 Balanced 4`, battery, BIOS 1.13.0 | EC CPU 49–51 °C, below the curve start, so no fan writes. Step median 98 ms, p95 108 ms, max 127 ms (reads are slower at battery clocks); process CPU 0.9% of one core. Package power 4.44 W baseline vs 4.55 W loop (+0.11 W, within noise). |
| 2026-12-02 | MSI install, uninstall, reinstall | Install exit 0; service Running/Automatic, "fan control available"; `xpsm` on PATH; `Installer\Managed=1`; policy status written. Found `C:\ProgramData\XpsManager` pre-created by the user account with writable inherited ACLs, so logs and updates were correctly refused. Fixed: the MSI now owns the folder, `Logs` and `Updates` (owner Administrators, protected ACL). Uninstall exit 0 removed the service and files; reinstall exit 0 and the log started writing. |

Version 2 checks: [V2-VALIDATION.md](V2-VALIDATION.md). Sensor selection: [SENSOR-VALIDATION.md](SENSOR-VALIDATION.md).
