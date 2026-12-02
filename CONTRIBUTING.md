# Contributing

Thanks for helping. XPS Manager talks to laptop firmware, so the bar for changes that write anything is deliberately high.

## Reports

- **Bugs:** use the bug template and attach **App › Save diagnostics**. The report omits battery serial numbers and PPIDs. Check it before posting anyway.
- **Other Dell models:** say what works. Include the diagnostics, and whether fan speeds respond when you opt in under *App › Allow fan control on unverified models*. A model is added to `FanSupport.VerifiedModels` only after its fan limits have been checked on hardware.
- **Security issues:** report privately; see [SECURITY.md](SECURITY.md).

## Code

- Target: .NET (see `global.json`), Windows 11 x64. Build with `-warnaserror`.
- Run `dotnet run --project tools/TelemetryChecks -c Release -- --render` before opening a pull request. Add checks for new logic. Firmware access goes behind an interface (`IBiosClient`, `IFanClient`, `IFanLoopHardware`, `IThermalProfiles`, `IWindowsPowerModeClient`) so it can be faked.
- New firmware writes, SMM opcodes or WMI methods need a written justification and a hardware validation note in `docs/VALIDATION.md`. Never broaden the opcode or attribute allowlists without one.
- Fan behaviour must fail safe: any error, stop or unknown state returns control to the BIOS.
- Keep the UI within the design tokens in `Themes/Tokens.xaml`, and check both themes in the render output (`artifacts/*-light.png`, `*-dark.png`).

By contributing, you agree that your contributions are licensed under the [MIT licence](LICENSE).
