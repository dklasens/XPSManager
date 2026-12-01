# Security Policy

## Supported versions

Security fixes are released for the latest version of XPS Manager. Because the MSI bundles a self-contained .NET runtime, updating the machine's shared .NET runtime does not patch XPS Manager's bundled runtime; install the latest XPS Manager release when security updates are published.

## Reporting a vulnerability

Please **do not** open a public GitHub issue for security vulnerabilities.

Report vulnerabilities privately using [GitHub Private Vulnerability Reporting](https://github.com/dklasens/XPSManager/security/advisories/new).

Please include:

- A clear description of the vulnerability and affected component (app, background service, CLI, installer, or BIOS/WMI boundary).
- Steps to reproduce or a minimal proof of concept.
- Your Windows version, laptop model, BIOS version, and XPS Manager version (omit serial numbers, PPIDs, and personal data).

## Scope and threat model

XPS Manager runs elevated and installs a `LocalSystem` Windows service (`XpsManagerService`) to access Dell's administrator-only BIOS WMI interface. Security-sensitive areas include:

- Privilege escalation from standard users to Administrator or `LocalSystem` (service ACLs, Program Files ACLs, HKLM configuration ACLs, mutex ACLs, DLL search paths, MSI upgrade/repair/uninstall).
- Unauthorized or unintended BIOS writes outside the validated thermal and battery charging attributes.
- Supply-chain, packaging, and checksum verification issues.

For architectural details, measured privilege boundaries, and previous hardening reviews, see [docs/SECURITY.md](docs/SECURITY.md).
