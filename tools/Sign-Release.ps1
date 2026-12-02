<#
.SYNOPSIS
Signs a draft GitHub release's checksums with the offline release key and, with -Publish, publishes it.

.DESCRIPTION
CI creates each tagged release as a draft. This script downloads the draft's assets, checks them against
SHA256SUMS.txt, signs SHA256SUMS.txt (bound to the version) with your encrypted release key, uploads
SHA256SUMS.txt.sig, and optionally publishes the release. XPS Manager's updater installs only releases whose
checksums carry this signature. The password is typed at the prompt; the key never leaves this machine.

.EXAMPLE
./tools/Sign-Release.ps1 -Tag v3.0.1 -Publish
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^v\d+\.\d+\.\d+$')][string]$Tag,
    [string]$KeyFile = (Join-Path $env:USERPROFILE '.xpsmanager\release-signing-key.pem'),
    [string]$Repository = 'dklasens/XPSManager',
    [switch]$Publish
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if (-not (Test-Path -LiteralPath $KeyFile)) { throw "No release key at $KeyFile. Create one with tools/New-ReleaseSigningKey.ps1." }
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'The GitHub CLI (gh) is required.' }

$work = Join-Path ([IO.Path]::GetTempPath()) ('xpsm-sign-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
try {
    gh release download $Tag --repo $Repository --dir $work --pattern 'SHA256SUMS.txt' --pattern 'XpsManager.exe' --pattern '*.msi' --pattern '*.zip'
    if ($LASTEXITCODE) { throw 'Could not download the release assets.' }

    # Sign only what is actually attached to the release.
    $sums = Join-Path $work 'SHA256SUMS.txt'
    foreach ($line in Get-Content -LiteralPath $sums) {
        if ($line -notmatch '^([0-9a-f]{64})\s+\*?(.+)$') { continue }
        $file = Join-Path $work $Matches[2]
        if (-not (Test-Path -LiteralPath $file)) { throw "SHA256SUMS.txt lists $($Matches[2]), which is not attached to the release." }
        $actual = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $Matches[1]) { throw "$($Matches[2]) does not match SHA256SUMS.txt." }
        Write-Host "checked $($Matches[2])"
    }

    $signature = Join-Path $work 'SHA256SUMS.txt.sig'
    dotnet run --project (Join-Path $repo 'tools/ReleaseSigner') -c Release -- sign $KeyFile $Tag.Substring(1) $sums $signature
    if ($LASTEXITCODE) { throw 'Signing failed.' }

    gh release upload $Tag $signature --repo $Repository --clobber
    if ($LASTEXITCODE) { throw 'Could not upload the signature.' }
    if ($Publish) {
        gh release edit $Tag --repo $Repository --draft=false --latest
        if ($LASTEXITCODE) { throw 'Could not publish the release.' }
        Write-Host "Published $Tag."
    } else {
        Write-Host "Uploaded the signature. Publish with: gh release edit $Tag --repo $Repository --draft=false --latest"
    }
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
