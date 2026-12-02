param(
    [ValidateRange(30,600)][int]$Seconds = 180,
    [ValidateSet('idle','exercise')][string]$Mode = 'idle',
    [switch]$Elevated
)
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$exe = Join-Path $repo 'tools/SensorChecks/bin/Release/net10.0-windows/SensorChecks.exe'
if (!(Test-Path -LiteralPath $exe)) { throw 'Build tools/SensorChecks in Release first.' }
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (!$isAdmin) {
    if ($Elevated) { throw 'Windows administrator elevation was not granted.' }
    $script = Join-Path $PSScriptRoot 'Run-SensorComparison.ps1'
    $arguments = @('-NoProfile','-File',('"' + $script + '"'),'-Seconds',"$Seconds",'-Mode',$Mode,'-Elevated')
    $process = Start-Process -FilePath (Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe') `
        -ArgumentList $arguments -Verb RunAs -WindowStyle Hidden -PassThru
    if (!$process.WaitForExit(($Seconds + 90) * 1000)) { throw 'Sensor comparison did not finish within its time budget.' }
    exit $process.ExitCode
}
$run = Join-Path $repo ('artifacts/sensor-validation/run-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N').Substring(0,6))
New-Item -ItemType Directory -Path $run | Out-Null
$run | Set-Content -LiteralPath (Join-Path $repo 'artifacts/sensor-validation/latest-run.txt')
function Invoke-SensorTool([string]$Arguments, [string]$LogName, [int]$TimeoutSeconds) {
    # Windows PowerShell 5 can turn native stderr into a terminating error before
    # redirection flushes. Capture both streams directly and always retain the exit code.
    $start = New-Object System.Diagnostics.ProcessStartInfo
    $start.FileName = $exe
    $start.Arguments = $Arguments
    $start.WorkingDirectory = $repo
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $start
    try {
        if (!$process.Start()) { throw 'Could not start the sensor helper.' }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $timedOut = !$process.WaitForExit($TimeoutSeconds * 1000)
        if ($timedOut) {
            $process.Kill()
            if (!$process.WaitForExit(5000)) { throw 'Sensor helper did not exit after termination was requested.' }
        }
        $exitCode = $process.ExitCode
        [IO.File]::WriteAllText((Join-Path $run $LogName), $stdout.Result + $stderr.Result + "`r`nExit code: $exitCode`r`nTimed out: $timedOut`r`n")
        if ($timedOut) { throw "Sensor helper timed out after $TimeoutSeconds seconds; see $LogName." }
        if ($exitCode -ne 0) { throw "Sensor helper failed with exit code $exitCode; see $LogName." }
    } finally { $process.Dispose() }
}
try {
    # Discover the exact HWiNFO reference before any platform reads or optional workload.
    Invoke-SensorTool ('--inventory "' + (Join-Path $run 'inventory-before.json') + '"') 'inventory.log' 20
    Invoke-SensorTool ('--capture "' + $run + '" ' + $Seconds + ' ' + $Mode) 'capture.log' ($Seconds + 30)
    Invoke-SensorTool ('--analyse "' + $run + '"') 'analysis.log' 20
    '0' | Set-Content -LiteralPath (Join-Path $run 'exit.txt')
} catch {
    $_ | Out-String | Set-Content -LiteralPath (Join-Path $run 'launcher-error.txt')
    '1' | Set-Content -LiteralPath (Join-Path $run 'exit.txt')
    exit 1
}
