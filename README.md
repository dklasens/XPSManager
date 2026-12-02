# XPS Manager

XPS Manager is a small, free app that controls battery charging, cooling and fans on Dell XPS laptops. It replaces the power features of Dell Optimizer.

With it you can:

- choose how your battery charges, for example stopping at 80% to make it last longer
- pick how hard the laptop cools itself: Quiet, Optimized, Cool or Ultra
- switch all of this automatically when you plug in or unplug
- set your own fan speeds, or leave the fans to the laptop
- see live battery, power, temperature and fan readings

It was built and tested on the **XPS 14 (DA14260)**. Charging and cooling settings should work on most recent Dell laptops. Custom fan control is switched on only for tested models.

> XPS Manager is not made by Dell. It changes laptop settings, and, if you turn it on, fan speeds. Use it at your own risk. The laptop's own overheating protection is always active.

## Install

Download the latest version from the [Releases page](https://github.com/dklasens/XPSManager/releases).

- **Installer (`XpsManager-<version>-win-x64.msi`), recommended.** Installs XPS Manager with a Start menu shortcut. Your settings keep working in the background, even when the window is closed, before you sign in and after sleep.
- **Portable (`XpsManager.exe`).** One file, nothing to install. Your settings only work while XPS Manager is open or in the notification area (the icons near the clock).

You need Windows 11 (64-bit). XPS Manager asks for administrator permission when it opens, because Dell only lets administrators change these settings. If you turn on **Start with Windows**, the installed version starts quietly in the notification area without asking.

Windows may show a *"Windows protected your PC"* warning the first time you run the download, because the app isn't signed with a paid certificate. Choose **More info › Run anyway** if you downloaded it from this page.

**Using Dell Optimizer?** Turn off its "Synchronize thermal management mode with Windows power mode" option, or uninstall it. Otherwise the two apps keep changing each other's settings.

## How to use it

The window has four tabs.

### Home

Your everyday settings. A choice is applied as soon as you click it, and the app confirms once the laptop has accepted it.

- **Battery charging:** Adaptive, Standard, ExpressCharge (faster charging), Primarily AC use (best if you're usually plugged in), or Custom (you choose when charging starts and stops, then click **Apply**).
- **Cooling (thermal profile):** Quiet, Optimized, Cool or Ultra.
- **Fans:** Auto (the laptop decides), Curve (follow one of your fan curves) or Fixed (one steady speed).

Warnings, for example if Dell Optimizer is installed, appear in a bar under the tabs.

### Automation

Windows already has a power mode for when you're plugged in and one for when you're on battery (Settings › System › Power). XPS Manager can follow it: turn on **Follow Windows power mode** and choose what each mode should do. For example:

| Windows power mode | Cooling | Fans |
| --- | --- | --- |
| Best performance (plugged in) | Ultra | Turbo curve |
| Balanced | Optimized | Auto |
| Best power efficiency (on battery) | Quiet | Auto |
| Energy saver | Quiet | Auto |

Plugging in or unplugging then switches everything for you.

**Fan curves** tell the fans how fast to spin at each temperature. Drag the points to shape a curve, double-click to add a point and right-click to remove one. Three ready-made curves are included: Quiet, Balanced and Turbo.

Fan control has safety limits:
- Below the curve's first point, the laptop runs the fans itself as normal, so they can slow down or stop.
- If the processor reaches **90 °C**, the fans run at full speed until it cools to 84 °C, whatever your curve or fixed speed says.
- If the temperature can't be read, the laptop takes back control of the fans.
- Speeds stay within a tested range, rise quickly and fall gently.
- When XPS Manager stops, the fans go back to the laptop's control. After sleep, your curve comes back automatically.

Curves also run on battery. On the XPS 14 that uses about 0.1 W, and the Automation tab shows the live cost. You can switch this off if you prefer.

### Monitor

Live readings: battery drain, processor power, temperature and fan speed, each with a one-minute graph. Open the sections below them for more detail, such as processor and graphics speeds, battery health and time left.

### Settings

Light or dark theme, the notification-area icon, **Start with Windows**, updates, details about your laptop, and **Save diagnostics** for bug reports.

### Notification-area icon

Click the icon for a small quick panel with battery, charging, cooling and fans. Double-click opens the full window. Right-click for a menu.

## Updates

XPS Manager checks for new versions once a day (you can turn this off in Settings). When one is available, a message appears under the tabs; click **Install** and the app updates and restarts.

Updates are only installed if they carry the developer's digital signature, so a tampered or fake download is refused.

## Supported laptops

| Laptop | Charging and cooling | Temperatures | Custom fan control |
| --- | --- | --- | --- |
| XPS 14 (DA14260) | Yes | Yes | **Yes, tested** |
| Other recent Dell laptops | Usually | Usually | Off unless you allow it in Settings |

Have another Dell model? Reports are welcome. Open an issue and attach the file from **Settings › Save diagnostics**. It doesn't include your battery's serial number.

## Command line

The installer also adds an `xpsm` command. Run it in a terminal opened as administrator:

```powershell
xpsm status
xpsm charge Custom 50 80
xpsm thermal Quiet
xpsm fan Balanced
xpsm fan 5000
xpsm fan auto
xpsm link on
```

Add `--json` for machine-readable output. Fan curves and fixed speeds are applied by the background service or the app. If neither is running, `xpsm` saves your choice and tells you it isn't applied yet.

## For developers

Build with the .NET SDK pinned in `global.json`:

```powershell
dotnet build XpsManager.slnx -c Release -warnaserror
dotnet run --project tools/TelemetryChecks -c Release -- --render
./tools/Build-Installer.ps1
```

More detail: [how it works](docs/TECHNICAL.md), [testing](docs/VALIDATION.md), [releasing](docs/RELEASING.md), [security](SECURITY.md), [contributing](CONTRIBUTING.md) and the [licence](LICENSE).
