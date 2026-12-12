# XPS Manager validation

See [the 3.2 validation record](3.2-VALIDATION.md) for the current measurements and outstanding on-device checks.

## v3.1 validation

Hardware-free checks run in CI on every push (`tools/TelemetryChecks`). The checks below need a real laptop and are recorded here per release. Use a validated model (XPS 14 DA14260) for anything that writes fans.

## Automated (CI)

- [x] Fan curve validation, interpolation, presets
- [x] Fan safety state machine: hysteresis, ramp-down limit, critical latch (90/84 °C), sensor loss (3 reads), resume re-assert
- [x] Fan loop host: no polling with BIOS auto, restore on dispose, failed-write handback
- [x] Policy normalisation, JSON round trip, thermal spelling aliases, linked/unlinked fan edits
- [x] Policy engine against fake Windows/firmware/fans: mode changes, AC/DC, battery fallback, unsupported profiles, no fan hardware
- [x] Updater: version parsing, asset selection, GitHub-only URLs, checksum parsing
- [x] Adversarial review regressions (`ReviewChecks`, fake firmware): failed handback retried and reported until accepted; write-and-rollback failure; thermal error does not block the fan rule; stalled sensor read bounded with one read in flight; release signature (trusted, other key, tampered, replayed version, malformed, no key, unsigned release not offered); Authenticode on a signed and a tampered file; writable staging folder rejected; null curve point; field-level policy edits; metadata size limits; shared telemetry leases. Fan ownership, the app-to-service hand-over on one shared fake controller, and the protected-folder case run when elevated. Downloads for both the MSI and the portable EXE against fixtures: only the trusted signature installs (another key, empty, other version, tampered payload and no compiled-in key are refused); a signed build refuses an unsigned update. Service existence (absent, running, stopped). Steady BIOS auto writes status once and reads no sensors.
- [x] Render: all four tabs, light and dark, 600 and 560 DIPs (Controls and Metrics fit without scrolling)

## On-device checks for v3.1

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
- [ ] v3.1.1: under sustained load with the Quiet thermal profile and a gentle curve, the fans go to full speed when the EC CPU reaches 90 °C (Automation shows *Full speed*), and the curve resumes, easing down, once it falls to 84 °C.
- [ ] Stop the service from `services.msc` while a curve is running: fans return to BIOS auto.
- [ ] Kill the service (`taskkill /f`) while a fixed 3,000 RPM speed runs under load: record the time until the restarted service hands back, and show BIOS control by the EC fan speed rising with temperature above the fixed speed (not by the setting).
- [ ] Kill the app (portable, no service) while it hosts a fixed speed: record what the EC does until the next sleep, restart or app start, and how firmware control was established.
- [ ] Start the service while the tray app hosts a curve: the app hands back first, the service then drives the curve, and closing the app afterwards does not change the fans.
- [x] `xpsm fan 4000` with no service or app running: exit code 3, *saved, not applied*, and `xpsm --json` reports `control: bios`.
- [ ] With the service stopped and the app open (hosting locally), `xpsm fan 4000` is acknowledged by the app (*applied by the app*), and `xpsm --json` reports `control: fixed 4000 RPM`.
- [ ] Open and close the quick panel twenty times with the window open: process memory settles, and only one sampler runs (Monitor tab: full sample; otherwise battery only).

**Polling cost**
- [x] Run `--fan-bench 120 Balanced 2` on AC, and again on battery. Record the step median/p95, process CPU and the package power difference. Decided 2026-12-02: *Use curves on battery* is on by default (about 0.1 W measured).

**Tray, theme, updates**
- [ ] Start with Windows starts the tray without UAC after sign-in, and the window opens from the tray.
- [ ] Each theme (match Windows, light, dark) renders correctly, and switching Windows dark mode recreates the window.
- [ ] Update from a test release signed with the release key, for both the MSI and the portable copy: the signature and checksum are verified, the update installs, and the app relaunches. A release with a missing or wrong `SHA256SUMS.txt.sig` is not offered or is refused.

## Results

| Date | Check | Result |
| --- | --- | --- |
| 2026-12-02 | `--fan-bench 120 Balanced 2`, AC, BIOS 1.13.0 | EC CPU 50–52 °C stayed below the curve start (52 °C), so the BIOS kept control: 1 write (restore). Step median 69 ms, p95 78 ms, max 162 ms; process CPU 1.1% of one core (includes the bench's own 1 s power sampling). Package power 6.53 W baseline vs 5.95 W loop: no measurable cost. Fans returned to BIOS. |
| 2026-12-02 | `--fan-bench 120 Turbo 2`, AC, BIOS 1.13.0 | Entered manual mode and followed the curve as EC CPU rose 52→64 °C: 18 writes, no errors. Step median 69 ms, p95 108 ms (writes add ~40 ms), max 114 ms; process CPU 0.9%. Package power 6.32 W → 9.94 W, but EC temperature rose with it, so the system was busier during the phase; the loop's own CPU and step time did not change. Fans returned to BIOS on exit. RPM readback not captured. |
| 2026-12-02 | `--fan-bench 120 Balanced 4`, battery, BIOS 1.13.0 | EC CPU 49–51 °C, below the curve start, so no fan writes. Step median 98 ms, p95 108 ms, max 127 ms (reads are slower at battery clocks); process CPU 0.9% of one core. Package power 4.44 W baseline vs 4.55 W loop (+0.11 W, within noise). |
| 2026-12-02 | MSI install, uninstall, reinstall | Install exit 0; service Running/Automatic, "fan control available"; `xpsm` on PATH; `Installer\Managed=1`; policy status written. Found `C:\ProgramData\XpsManager` pre-created by the user account with writable inherited ACLs, so logs and updates were correctly refused. Fixed: the MSI now owns the folder, `Logs` and `Updates` (owner Administrators, protected ACL). Uninstall exit 0 removed the service and files; reinstall exit 0 and the log started writing. |

| 2026-12-02 | Adversarial-review fixes, elevated, BIOS 1.13.0 | All hardware-free checks pass elevated, including fan ownership hand-over (`Global\` mutex and release event) and the protected-folder case. MSI uninstall/install exit 0; service Running/Automatic. CLI with the service running: `xpsm --json` reports `control: bios`; `xpsm link on` is acknowledged by the service (status revision matched). With the service stopped and no app: `xpsm fan 4000` exits 3 *saved, not applied*, makes no fan write (`control: bios`, EC 3,799/3,771 RPM, still under BIOS control); `xpsm fan auto` applies once directly. Configuration restored byte-for-byte and the service restarted. |
| 2026-12-02 | `--telemetry-bench 25`, AC (review finding 9) | Basic sample (quick panel, Home, Settings): 0.19% of one logical processor, 2.0 KiB managed allocation per sample. Full sample (Monitor only): 1.06%, 388.7 KiB per sample. Review baseline for the full sampler running everywhere: 1.50%, 319.5 KiB. |
| 2026-12-02 | In-place upgrade 3.0.0 → v3.1 MSI | Install exit 0 over the 3.0.0 install (no uninstall); one entry left at 3.1.0, exe 3.1.0, service Running/Automatic with fan control, policy configuration unchanged. |
| 2026-12-02 | Final review pass, v3.1 MSI, elevated | All 13 review checks pass elevated, including the shared-controller hand-over and both download paths. Reinstall exit 0; service Running/Automatic. CLI repeated: service acknowledges `xpsm link`; with no host `xpsm fan 4000` exits 3 with no fan write; configuration restored. The checks no longer write to the machine log. |
| 2026-12-05 | Full-speed hardware ceiling probe, BIOS 1.13.0 | Commanded `0x01a3` (`BH=0x83`, `ECX=9500`) on XPS 14 DA14260 until both fans plateaued (<25 RPM delta for 5 consecutive seconds). Fan 0 settled at 7,033–7,042 RPM and Fan 1 settled at 8,219–8,230 RPM (EC CPU dropped 64→59 °C in 24 s), then `0x35a3` restored BIOS auto control cleanly. Validated raising `MaxTargetRpm` from 6,800 to 8,200 RPM for v3.1.2. |

Version 2 checks: [V2-VALIDATION.md](V2-VALIDATION.md). Sensor selection: [SENSOR-VALIDATION.md](SENSOR-VALIDATION.md).
