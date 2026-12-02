# Signing releases

XPS Manager's updater installs a release only when its `SHA256SUMS.txt` is signed by the maintainer's **offline release key**. The public half of that key is compiled into the app (`src/XpsManager.Core/ReleaseSigning.cs`). The private half never goes to GitHub or CI, so neither a compromised GitHub account nor a compromised workflow can ship an update that installed copies accept.

## One-time setup

Create the key on your own machine:

```powershell
./tools/New-ReleaseSigningKey.ps1
```

You'll be asked for a password of at least 12 characters. The script then:

- writes an ECDSA P-256 private key, encrypted with that password (AES-256, 600,000 PBKDF2 iterations), to `%USERPROFILE%\.xpsmanager\release-signing-key.pem`. That location is outside the repository and outside OneDrive.
- adds the public key to `ReleaseSigning.cs`.

Then:

1. Commit the `ReleaseSigning.cs` change. Builds from then on install only releases signed with this key.
2. Back up the key file offline, for example on an encrypted USB drive, and keep the password in a password manager.
3. Don't copy the key into the repository, OneDrive, CI secrets or a cloud drive.

Builds made before a key existed show updates but send users to the release page. The first release with a key must be installed by hand once.

## Each release

1. Set `<Version>` in `Directory.Build.props`, write `docs/releases/v<version>.md`, and record the on-device checks in [VALIDATION.md](VALIDATION.md).
2. Push the `v<version>` tag, always three parts (`v3.1.0`; the workflow checks it against `Directory.Build.props`). The release and the app call it by its short name, *XPS Manager v3.1*; a patch release keeps all three parts (*v3.1.1*). The workflow builds, tests and packages the release, then creates it as a **draft** with the EXE, ZIP, MSI and `SHA256SUMS.txt`.
3. Sign and publish:

   ```powershell
   ./tools/Sign-Release.ps1 -Tag v<version> -Publish
   ```

   The script:

   1. Downloads the draft's assets and checks each one against `SHA256SUMS.txt`.
   2. Asks for the key password.
   3. Signs `XPS Manager release v<version>` followed by the exact bytes of `SHA256SUMS.txt`.
   4. Uploads `SHA256SUMS.txt.sig` and publishes the release as *latest*.

   Without `-Publish`, it uploads the signature and leaves the release as a draft.

You can verify a signature with `dotnet run --project tools/ReleaseSigner -c Release -- verify <version> SHA256SUMS.txt SHA256SUMS.txt.sig`.

## Changing the key password

If the password may have been seen, re-encrypt the same key with a new one:

```powershell
dotnet run --project tools/ReleaseSigner -c Release -- password $env:USERPROFILE\.xpsmanagerelease-signing-key.pem
```

You type the current password, then the new one twice. The key, and the public key built into XPS Manager, stay the same, so nothing needs a new release. The file is only replaced once the new copy has been read back. Then replace any offline backups, because they still open with the old password.

## Rotating or replacing the key

`ReleaseSigning.PublicKeys` accepts several keys.

- **To rotate:** generate a new key with `-KeyFile` set to a new path and ship a release, signed with the old key, whose build contains both keys. Sign later releases with the new key, and remove the old key in a later version.
- **If the key is lost:** installed copies can't update automatically. Publish a release containing a new key and tell users to install it by hand.
- **If the key leaks:** do the same, and say so in the release notes.
