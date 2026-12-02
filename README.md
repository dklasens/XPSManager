# XPS Manager

XPS Manager is a portable battery charging, thermal profile, fan control, and hardware metrics utility for Dell laptops. Choose **Primarily AC use**, **ExpressCharge**, **Adaptive**, **Standard**, or **Custom** battery charging, switch Dell **Thermal profiles** (**Optimized**, **Cool**, **Quiet**, **Ultra**) with optional bidirectional **Windows Power Mode** syncing, set fan speed between **Auto** and **Custom** (`3,000–6,800 RPM` on the XPS 14 DA14260), and monitor live temperatures, fan RPM, and battery health in **Metrics**.

## Run the app

1. Open **XpsManager.exe** on Windows 11 x64 and approve the administrator prompt for Dell BIOS/diagnostic access. The executable includes the .NET desktop runtime.
2. On **Controls**, select a charging mode (and for Custom, adjust **Start below** and **Stop at**) and select **Write to BIOS**. Once the app shows **Verified in BIOS**, the firmware retains the charging setting until you change it. ExpressCharge is a persistent mode in this version.
3. Under **Thermal profile**, select **Optimized**, **Cool**, **Quiet**, or **Ultra** to apply immediately in BIOS. Enable **Link Windows power mode** to keep Dell's thermal profile synced with Windows Power Mode (`Ultra` ↔ `Best performance`, `Optimized` ↔ `Balanced`, `Cool`/`Quiet` ↔ `Best power efficiency`).
4. Under **Fan speed**, choose **Auto** or **Custom** to apply immediately. Selecting **Custom** reveals a **Target RPM** slider (`3,000–6,800 RPM` in 100 RPM steps) that sends direct RPM commands to both fans. Custom fan speed stays active if you close the window and resets to **Auto** on sleep or restart; select **Auto** anytime to restore BIOS automatic fan control.

**Re-read** checks the current BIOS, power mode, and fan state. **Discard** drops pending charging edits. **Metrics** shows live EC temperatures, fan RPM, thermal/power state, and battery measurements while the window is open.

The app targets the Dell XPS 14 DA14260. Other models need Dell’s compatible BIOS WMI provider. Password-protected BIOS settings are read-only. The executable is unsigned.

## Moving from version 2

If an old ExpressCharge timer is active, use **Return now** in version 2 before removing it, or choose your desired charging mode in version 3 after removal. Remove an old MSI installation through **Settings → Apps → Installed apps**. For an old portable service, use **Automatic → Remove background service** in the original downloaded copy. Opening version 3 leaves an independently installed older service alone.

## Build and downloads

Build the self-contained EXE from this checkout with the .NET SDK in `global.json`.

```powershell
dotnet publish src/XpsManager.App -c Release -r win-x64 --self-contained true -p:PublishProfile=SingleFile
```

The result is `dist/XpsManager.exe`. Version 3 release packages include the same portable app and an optional charging CLI. The release page lists published versions. [GitHub releases](https://github.com/dklasens/XPSManager/releases)

See the [technical notes](docs/TECHNICAL.md), [release checks](docs/RELEASE-READINESS.md), [security policy](SECURITY.md) and [license](LICENSE).
