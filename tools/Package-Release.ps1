param([string]$Version = '')
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$projectVersion = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props'))).Project.PropertyGroup.Version
if (!$Version) { $Version = $projectVersion }
if ($Version -ne $projectVersion) { throw "Expected project version $projectVersion." }

$stage = Join-Path $repo ('artifacts/release-package/' + [Guid]::NewGuid().ToString('N'))
$release = Join-Path $repo "artifacts/release/$Version"
$package = Join-Path $stage 'package'
New-Item -ItemType Directory -Path $package,$release -Force | Out-Null

function Publish-Portable([string]$Project, [string]$ExeName, [string[]]$Options) {
    $output = Join-Path $stage $Project
    dotnet publish (Join-Path $repo "src/$Project") -c Release -r win-x64 --self-contained true @Options -o $output
    if ($LASTEXITCODE) { throw "$Project publish failed." }
    $files = @(Get-ChildItem -LiteralPath $output -Recurse -File)
    if ($files.Count -ne 1 -or $files[0].Name -ne $ExeName) { throw "Expected a single $ExeName." }
    Copy-Item -LiteralPath $files[0].FullName -Destination $package
}

Publish-Portable 'XpsManager.App' 'XpsManager.exe' @('-p:PublishProfile=SingleFile')
Publish-Portable 'XpsManager.Cli' 'xpsm.exe' @('-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:EnableCompressionInSingleFile=true','-p:DebugType=none')

$cli = Join-Path $package 'xpsm.exe'
foreach ($command in 'auto','boost') {
    & $cli $command status --json
    if ($LASTEXITCODE -ne 2) { throw "Packaged CLI accepted retired command $command." }
}
& $cli --help
if ($LASTEXITCODE) { throw 'Packaged CLI did not launch.' }

Copy-Item -LiteralPath (Join-Path $repo 'README.md'),(Join-Path $repo 'LICENSE'),(Join-Path $repo 'SECURITY.md') -Destination $package
$docs = New-Item -ItemType Directory -Path (Join-Path $package 'docs')
Copy-Item -LiteralPath (Join-Path $repo 'docs/TECHNICAL.md'),(Join-Path $repo 'docs/SECURITY.md'),(Join-Path $repo 'docs/RELEASE-READINESS.md'),(Join-Path $repo 'docs/VALIDATION.md'),(Join-Path $repo 'docs/3.2-VALIDATION.md') -Destination $docs.FullName
$licenses = New-Item -ItemType Directory -Path (Join-Path $package 'licenses')
Get-ChildItem -LiteralPath (Join-Path $repo 'src/XpsManager.App/Assets/Fonts') -Filter '*.txt' | Copy-Item -Destination $licenses.FullName
$nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$runtime = Get-Content -Raw -LiteralPath (Join-Path $repo 'src/XpsManager.App/bin/Release/net10.0-windows/win-x64/XpsManager.runtimeconfig.json') | ConvertFrom-Json
foreach ($framework in $runtime.runtimeOptions.includedFrameworks) {
    $runtimeDir = Join-Path $nuget ($framework.name.ToLowerInvariant() + '.runtime.win-x64/' + $framework.version)
    foreach ($notice in @('LICENSE', 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) {
        $path = Join-Path $runtimeDir $notice
        if (Test-Path -LiteralPath $path) {
            Copy-Item -LiteralPath $path -Destination (Join-Path $licenses.FullName ($framework.name + '-' + $notice))
        }
    }
}

$zipName = "XpsManager-$Version-win-x64.zip"
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archivePath = Join-Path $stage $zipName
[IO.Compression.ZipFile]::CreateFromDirectory($package, $archivePath)
$exeHash = (Get-FileHash -LiteralPath (Join-Path $package 'XpsManager.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
$archive = [IO.Compression.ZipFile]::OpenRead($archivePath)
try {
    $stream = $archive.GetEntry('XpsManager.exe').Open()
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $archivedHash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose(); $stream.Dispose() }
    if ($exeHash -ne $archivedHash) { throw 'Archived EXE checksum mismatch.' }
} finally { $archive.Dispose() }
Copy-Item -LiteralPath $archivePath,(Join-Path $package 'XpsManager.exe') -Destination $release

# The MSI installs the service, Start menu shortcut and CLI. The in-app updater selects it by this exact name.
& (Join-Path $PSScriptRoot 'Build-Installer.ps1') -Version $Version
if ($LASTEXITCODE) { throw 'MSI build failed.' }
$msiName = "XpsManager-$Version-win-x64.msi"
Copy-Item -LiteralPath (Join-Path $repo "installer/bin/Release/$msiName") -Destination $release

# GNU sha256sum treats a CR from Windows CRLF as part of the filename, so write LF.
$lines = foreach ($name in @('XpsManager.exe', $zipName, $msiName)) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $release $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
}
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS.txt'), (($lines -join "`n") + "`n"), [Text.Encoding]::ASCII)
@{version=$Version; commit=$env:GITHUB_SHA; signed=$false} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $release 'build-info.json') -Encoding utf8
Copy-Item -LiteralPath (Join-Path $repo "docs/releases/v$Version.md") -Destination (Join-Path $release 'RELEASE-NOTES.md')
Write-Output "Verified portable EXE, ZIP and MSI in $release"
