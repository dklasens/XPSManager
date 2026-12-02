# Release checks

Build with the SDK selected by `global.json` on Windows.

```powershell
dotnet build XpsManager.slnx -c Release -warnaserror
dotnet run --project tools/TelemetryChecks -c Release -- --render
./tools/Package-Release.ps1
```

The packaging script:

1. Publishes the single-file `XpsManager.exe` and `xpsm.exe`, checks that each is a single self-contained executable, and checks that the packaged CLI launches and rejects retired commands.
2. Zips them with the documentation and licence notices, and verifies the archived EXE against the standalone file.
3. Builds the MSI (`tools/Build-Installer.ps1`): a self-contained ReadyToRun payload, the service, the CLI on PATH, and the event log source.
4. Writes `SHA256SUMS.txt` covering the EXE, ZIP and MSI with LF line endings, so `sha256sum --check` works on Linux.

Output goes to `artifacts/release/<version>/`. The in-app updater relies on the asset names `XpsManager.exe`, `XpsManager-<version>-win-x64.msi`, `SHA256SUMS.txt` and `SHA256SUMS.txt.sig`. Don't rename them.

## Cutting a release

1. Set `<Version>` in `Directory.Build.props` and write `docs/releases/v<version>.md`.
2. Complete the on-device checks in [VALIDATION.md](VALIDATION.md) and record the results.
3. Push a `v<version>` tag. The workflow verifies the tag matches the project version, builds, runs the checks, packages, checksums, and creates the release as a **draft**.
4. Sign and publish it with `./tools/Sign-Release.ps1 -Tag v<version> -Publish` ([RELEASING.md](RELEASING.md)). Installed copies ignore drafts and unsigned releases.
5. Installed copies see the update within a day, or immediately with **Settings › Check now**.

## Before public release

- [ ] Create the offline release key and commit its public half (`tools/New-ReleaseSigningKey.ps1`, [RELEASING.md](RELEASING.md)). Until then, updates are shown but not installed automatically.
- [ ] Authenticode code signing for `XpsManager.exe`, `xpsm.exe` and the MSI. This also turns on the updater's publisher pinning.
- [ ] GitHub artifact attestations (`actions/attest-build-provenance`) for the release assets.
- [ ] Private vulnerability reporting enabled on the repository.
