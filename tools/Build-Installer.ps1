param([string]$Version = '')
$ErrorActionPreference = 'Stop'
if (!$Version) { $Version = ([xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot '../Directory.Build.props'))).Project.PropertyGroup.Version }
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw 'Use a three-part numeric version.' }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
# A fresh payload prevents removed/renamed assemblies from leaking into a later installer.
# Do not recursively delete a directory in a OneDrive-backed or redirected workspace.
$payload = Join-Path $repo ('artifacts/installer-payload/' + [Guid]::NewGuid().ToString('N'))
# Publish CLI first, then WPF app into the shared self-contained runtime directory.
dotnet publish (Join-Path $repo 'src/XpsManager.Cli') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false -p:PublishReadyToRun=true -p:DebugType=none -p:Version=$Version -o $payload
if ($LASTEXITCODE) { throw 'CLI publish failed.' }
dotnet publish (Join-Path $repo 'src/XpsManager.App') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=false -p:PublishReadyToRun=true -p:DebugType=none -p:Version=$Version -o $payload
if ($LASTEXITCODE) { throw 'App publish failed.' }
Copy-Item -LiteralPath (Join-Path $repo 'README.md'),(Join-Path $repo 'LICENSE'),(Join-Path $repo 'SECURITY.md') -Destination $payload
$docsDest = Join-Path $payload 'docs'
New-Item -ItemType Directory -Path $docsDest -Force | Out-Null
foreach ($doc in @('TECHNICAL.md', 'SECURITY.md', 'RELEASE-READINESS.md', 'VALIDATION.md', '3.2-VALIDATION.md')) {
    $src = Join-Path $repo "docs/$doc"
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination $docsDest }
}
$releasesSrc = Join-Path $repo 'docs/releases'
if (Test-Path -LiteralPath $releasesSrc) { Copy-Item -LiteralPath $releasesSrc -Destination $docsDest -Recurse }
$licenses = Join-Path $payload 'licenses'
New-Item -ItemType Directory -Path $licenses -Force | Out-Null
Get-ChildItem -LiteralPath (Join-Path $repo 'src/XpsManager.App/Assets/Fonts') -Filter '*.txt' |
    Copy-Item -Destination $licenses
$packageRoot = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget/packages' }
$runtime = Get-Content -LiteralPath (Join-Path $payload 'XpsManager.runtimeconfig.json') -Raw | ConvertFrom-Json
foreach ($framework in $runtime.runtimeOptions.includedFrameworks) {
    $package = Join-Path $packageRoot ($framework.name.ToLowerInvariant() + '.runtime.win-x64/' + $framework.version)
    foreach ($notice in @('LICENSE', 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) {
        $noticeFile = Join-Path $package $notice
        if (Test-Path -LiteralPath $noticeFile) {
            Copy-Item -LiteralPath $noticeFile -Destination (Join-Path $licenses ($framework.name + '-' + $notice + '.txt'))
        }
    }
}
# WiX incremental inputs do not reliably detect a changed preprocessor payload path.
dotnet build (Join-Path $repo 'installer/XpsManager.Installer.wixproj') -t:Rebuild -c Release -p:Version=$Version -p:PayloadDirectory=$payload
if ($LASTEXITCODE) { throw 'MSI build failed.' }
