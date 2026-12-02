# Release checks

Build with the SDK selected by `global.json` on Windows.

```powershell
dotnet build XpsManager.slnx -c Release -warnaserror
dotnet run --project tools/TelemetryChecks -c Release -- --render
./tools/Package-Release.ps1
```

The packaging script publishes the WPF application and optional CLI to separate clean directories. Each must contain one self-contained Windows x64 executable. It checks the published CLI, packages documentation and license notices, and verifies that the archived GUI executable matches the standalone download. The files and SHA-256 checksums go to `artifacts/release/<version>/`.

The automated charging checks use simulated firmware, including partial failures and incorrect read-backs. A hardware check requires a compatible Dell laptop, administrator approval and an explicitly selected charging change. Verify the selected mode and any custom thresholds, close the app, reopen it and compare the BIOS values.

A matching version tag triggers the existing GitHub release workflow. Historical v2 validation applies to the retired service-based releases. [v2 validation](V2-VALIDATION.md)
