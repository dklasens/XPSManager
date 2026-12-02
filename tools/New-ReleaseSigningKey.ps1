<#
.SYNOPSIS
Creates the offline release signing key and compiles its public half into XPS Manager.

.DESCRIPTION
Writes an ECDSA P-256 private key, encrypted with a password you type, to -KeyFile (outside the repository and
outside OneDrive by default), and adds the public key to src/XpsManager.Core/ReleaseSigning.cs. Commit that change:
builds from then on install only releases signed with this key. Back the key file up offline and keep the password
in a password manager. Losing it means shipping a release that adds a new key before old copies can update.
#>
param([string]$KeyFile = (Join-Path $env:USERPROFILE '.xpsmanager\release-signing-key.pem'))
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$full = [IO.Path]::GetFullPath($KeyFile)
if ($full.StartsWith($repo, [StringComparison]::OrdinalIgnoreCase)) { throw 'Keep the private key outside the repository.' }
dotnet run --project (Join-Path $repo 'tools/ReleaseSigner') -c Release -- keygen $full --source (Join-Path $repo 'src/XpsManager.Core/ReleaseSigning.cs')
if ($LASTEXITCODE) { throw 'Key generation failed.' }
