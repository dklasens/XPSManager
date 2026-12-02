# Security Policy

## Supported versions

Security fixes are released for the latest version of XPS Manager. Both the MSI and the portable EXE bundle the .NET runtime, so install updates promptly. The in-app updater checks daily unless you turn it off.

## Reporting a vulnerability

Please **do not** open a public GitHub issue for security vulnerabilities.

Report vulnerabilities privately using [GitHub Private Vulnerability Reporting](https://github.com/dklasens/XPSManager/security/advisories/new).

Please include:

- A clear description of the vulnerability and the affected component (app, service, CLI, installer, updater, or BIOS/EC boundary).
- Steps to reproduce or a minimal proof of concept.
- Your Windows version, laptop model, BIOS version and XPS Manager version. Omit serial numbers, PPIDs and personal data.

## Scope

XPS Manager runs an elevated UI and, when installed, a LocalSystem service. Both reach Dell's BIOS and EC through WMI. Security-sensitive areas include:

- privilege escalation through the service, its configuration, the sign-in task or the install folder
- unintended firmware or fan writes, or unsafe fan states
- the self-updater's download, verification and installation path
- native DLL loading and the cross-process mutex
- supply chain, packaging and checksum verification

The design and its known limitations are described in [docs/SECURITY.md](docs/SECURITY.md).
