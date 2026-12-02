# Security Policy

## Supported versions

Security fixes are released for the latest version of XPS Manager. The portable app bundles its .NET runtime. Use an updated executable when runtime security fixes are released.

## Reporting a vulnerability

Please **do not** open a public GitHub issue for security vulnerabilities.

Report vulnerabilities privately using [GitHub Private Vulnerability Reporting](https://github.com/dklasens/XPSManager/security/advisories/new).

Please include:

- A clear description of the vulnerability and affected component (app, CLI, portable package, or BIOS/WMI boundary).
- Steps to reproduce or a minimal proof of concept.
- Your Windows version, laptop model, BIOS version, and XPS Manager version (omit serial numbers, PPIDs, and personal data).

## Scope and threat model

XPS Manager runs elevated to access Dell’s BIOS WMI interface. Security-sensitive areas include the local BIOS mutex, native DLL loading and unintended writes outside the three battery charging attributes.

Reports about supply-chain, packaging and checksum verification issues are also welcome.

For architectural details, measured privilege boundaries, and previous hardening reviews, see [docs/SECURITY.md](docs/SECURITY.md).
