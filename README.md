# XPS Manager

A small, open-source replacement for Dell Optimizer's power features on Dell XPS laptops. It sets battery charging and Dell thermal profiles, follows the Windows power mode automatically, runs custom fan curves against the Dell EC CPU temperature, and shows live power, clock, temperature and battery metrics.

Developed and validated on the **XPS 14 DA14260**. Charging and thermal profiles use Dell's standard BIOS WMI provider and should work on other recent Dell laptops; **fan control is enabled only on validated models** (see [Supported hardware](#supported-hardware)).

> XPS Manager is not affiliated with Dell. It changes firmware settings and, if you enable it, fan control. Use it at your own risk. Firmware thermal protection and CPU throttling always remain active.

## Install

Download from [GitHub releases](https://github.com/dklasens/XPSManager/releases):

- **`XpsManager-<version>-win-x64.msi` (recommended).** Installs XPS Manager to Program Files with a background service, a Start menu shortcut and the `xpsm` command-line tool. Automation keeps working when the window is closed, before sign-in and after sleep.
- **`XpsManager.exe` (portable).** A single file with no installation. Automation runs while XPS Manager is open or in the notification area. There is no background service and no "Start with Windows".

Windows 11 x64 is required. XPS Manager asks for administrator approval when it opens, because Dell's BIOS and EC interfaces are administrator-only. With **Start with Windows**, the installed copy starts in the tray at sign-in without a prompt.

If **Dell Optimizer** is installed, turn off its "Synchronize thermal management mode with Windows power mode" option or uninstall it. Otherwise the two apps keep overriding each other.

## Use it

**Home** is the everyday screen. A choice writes as soon as you pick it, and its section reports *Writing…* then *Verified in BIOS* once the app has read the value back. The blue square marks what the firmware holds.

- **Battery charging:** Adaptive, Standard, ExpressCharge, Primarily AC use, or Custom start/stop limits. Custom limits are the one setting with an explicit **Apply**, so dragging a slider doesn't write on every step.
- **Thermal profile:** Optimized, Cool, Quiet or Ultra. With **Follow Windows power mode** on (in Automation), Home shows which Windows mode is choosing the profile instead.
- **Fans:** Auto (the BIOS), Curve (pick one of your curves) or Fixed (a target speed). With the link on, the choice is saved for the current Windows power mode.

Errors, warnings (such as a BIOS administrator password or a Dell Optimizer conflict) and updates appear in one bar under the tabs.

**Automation** follows Windows. Windows already keeps a separate power mode for *plugged in* and *on battery* (Settings › System › Power). Map each Windows mode to a Dell thermal profile and a fan behaviour. For example:

| Windows power mode | Thermal profile | Fans |
| --- | --- | --- |
| Best performance (plugged in) | Ultra | Turbo curve |
| Balanced | Optimized | BIOS auto |
| Best power efficiency (on battery) | Quiet | BIOS auto |
| Energy saver | Quiet | BIOS auto |

Plugging in or unplugging then switches everything automatically.

**Fan curves** plot fan speed against the Dell EC CPU temperature. Drag the points; double-click adds one and right-click removes one. Three presets are included: Quiet, Balanced and Turbo.

- Below the curve's first point, the BIOS controls the fans, so they can idle or stop as usual.
- At **90 °C**, or if the temperature can't be read three times in a row, the BIOS takes over until it is safe again.
- Fan speeds stay within the validated 3,000–6,800 RPM range, rise immediately and fall gradually.
- Curves also run on battery, polling every 4 s. Measured on the XPS 14, that costs about 0.1 W, and the Automation tab shows the live cost. Rules set to BIOS auto never poll. To leave battery fans to the BIOS regardless, turn off *Use curves and fixed speeds on battery*.
- When the service or app stops, the fans return to BIOS control. Sleep also resets them, and XPS Manager reapplies your curve after resume.

The EC CPU temperature is the firmware's smoothed reading. It lags the per-core DTS temperatures shown by tools like HWiNFO, which suits fan control. [Sensor validation](docs/SENSOR-VALIDATION.md)

**Monitor** leads with battery draw, CPU package power, CPU temperature and fan speed, each with the last 60 seconds. Below them, collapsible groups cover EC temperatures, component power (Intel RAPL), P-core and E-core clocks and limits, GPU clocks and throttle reasons, display refresh, battery health and time left, and the fan loop's state and polling cost.

**Settings** covers the theme (match Windows, light or dark, switched in place), tray and Start with Windows, updates, About this PC (versions, battery serial and PPID) and diagnostics.

**Tray icon:** left-click opens the quick panel: battery, charging, thermal profile and fans, each applied when picked. Double-click opens the window. Right-click switches the Windows power mode, thermal profile, fans and the Windows link.

## Updates

XPS Manager checks GitHub once a day (you can turn this off in Settings). When a newer release exists, it shows a message under the tabs. **Install** downloads the MSI (installed copy) or the EXE (portable copy) and verifies it against the release's `SHA256SUMS.txt`, which must be signed by the maintainer's offline release key compiled into XPS Manager. If the running build is code-signed, the update must also carry a valid signature from the same publisher. XPS Manager then installs the update and restarts. A release without that signature is never installed automatically.

## Supported hardware

| Model | Charging and thermal | Temperatures | Fan control |
| --- | --- | --- | --- |
| XPS 14 DA14260 | Yes | Dell EC (DDV) | **Validated** |
| Other Dell laptops with the BIOS WMI provider | Usually | Usually | Off by default; opt in under App › *Allow fan control on unverified models* |

Fan reports for other models are welcome. Please attach **App › Save diagnostics** to an issue; the report omits battery serial numbers and PPIDs.

## Command line

The MSI adds `xpsm` to PATH. Run it from an administrator terminal:

```powershell
xpsm status --json
xpsm charge Custom 50 80
xpsm thermal Quiet
xpsm fan Balanced
xpsm fan 5000
xpsm fan auto
xpsm link on
```

Fan and link changes are saved to the policy that the service follows.

## Build

The .NET SDK version is pinned in `global.json`.

```powershell
dotnet build XpsManager.slnx -c Release -warnaserror
dotnet run --project tools/TelemetryChecks -c Release -- --render
dotnet publish src/XpsManager.App -c Release -r win-x64 --self-contained true -p:PublishProfile=SingleFile
./tools/Build-Installer.ps1
```

See the [technical notes](docs/TECHNICAL.md), [validation](docs/VALIDATION.md), [release checks](docs/RELEASE-READINESS.md), [security](SECURITY.md), [contributing](CONTRIBUTING.md) and [licence](LICENSE).
