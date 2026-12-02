# Portable application security

XPS Manager requests administrator privileges at launch because Dell restricts access to the BIOS WMI provider. The GUI and CLI validate requested charging and thermal changes against the values exposed by the current BIOS. The WMI writer accepts only `PrimaryBattChargeCfg`, `CustomChargeStart`, `CustomChargeStop`, and `ThermalManagement`. Application operations coordinate through an administrator/SYSTEM-only mutex and re-read the firmware after writes.

The application runs only while open. It stores no profile mappings or timer state. Native Windows calls in the application and Core are restricted to the system DLL search path. The .NET desktop runtime is bundled with the standalone executable. Updating that runtime requires rebuilding the portable release.

The version 2 service and installer used different privilege boundaries. Its release-specific checks are recorded in the [historical validation](V2-VALIDATION.md). For reporting, see the [security policy](../SECURITY.md).
