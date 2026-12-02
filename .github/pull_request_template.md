## What and why

## Checks
- [ ] `dotnet build XpsManager.slnx -c Release -warnaserror`
- [ ] `dotnet run --project tools/TelemetryChecks -c Release -- --render` (light and dark renders reviewed)
- [ ] Firmware/fan writes: none added, or justified with a hardware note in `docs/VALIDATION.md`
