# Offline only. Never launches XPS Manager, starts a trace or reads the machine.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Path,
    [switch] $Initialize
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$builds = '3.1.2', '3.2.0'
$paths = 'panel', 'window', 'menu'
$conditions = 'warm', 'cold', 'idle', 'resume'
$states = 'tray', 'panel', 'home', 'monitor', 'minimised'
$sources = 'AC', 'battery'
$openFile = Join-Path $Path 'openings.csv'
$costFile = Join-Path $Path 'resources.csv'

if ($Initialize) {
    if ((Test-Path -LiteralPath $openFile) -or (Test-Path -LiteralPath $costFile)) {
        throw 'Choose an empty directory to avoid replacing existing measurements.'
    }
    if (!(Test-Path -LiteralPath $Path)) { New-Item -ItemType Directory -Path $Path | Out-Null }
    $opens = foreach ($build in $builds) {
        foreach ($surface in $paths) {
            foreach ($condition in $conditions) {
                $count = if ($condition -eq 'warm') { 30 } else { 1 }
                foreach ($number in 1..$count) {
                    [pscustomobject]@{
                        Build=$build; Surface=$surface; Condition=$condition; Sample=$number
                        Source=''; FrameMs=''; ReadyMs=''; RefreshMs=''; GateMs=''; StallMs=''
                        Stable=''; Evidence=''; Reference=''
                    }
                }
            }
        }
    }
    $costs = foreach ($build in $builds) {
        foreach ($source in $sources) {
            foreach ($state in $states) {
                [pscustomobject]@{
                    Build=$build; Source=$source; State=$state; Seconds=''; CpuSeconds=''
                    Wakeups=''; ProviderCalls=''; WorkingSetMiB=''; BatteryWatts=''; Evidence=''; Reference=''
                }
            }
        }
    }
    $opens | Export-Csv -LiteralPath $openFile -NoTypeInformation -NoClobber
    $costs | Export-Csv -LiteralPath $costFile -NoTypeInformation -NoClobber
    return
}

function Read-Measurement($Row, [string] $Field) {
    $value = 0.0
    if (![double]::TryParse($Row.$Field, [Globalization.NumberStyles]::Float,
            [Globalization.CultureInfo]::InvariantCulture, [ref]$value) -or
        ![double]::IsFinite($value) -or ($Field -ne 'BatteryWatts' -and $value -lt 0)) {
        throw "Missing or invalid $Field in $($Row.Reference)"
    }
    return $value
}

function Test-Observation($Row) {
    if ($Row.Evidence -ne 'live' -or [string]::IsNullOrWhiteSpace($Row.Reference) -or
        $Row.Build -notin $builds -or $Row.Source -notin $sources) {
        throw 'Each row needs a known build, power source, live evidence and a trace or recording reference.'
    }
}

$opens = @(Import-Csv -LiteralPath $openFile)
$costs = @(Import-Csv -LiteralPath $costFile)
$seen = @{}
foreach ($row in $opens) {
    Test-Observation $row
    $key = "$($row.Build)/$($row.Surface)/$($row.Condition)/$($row.Sample)"
    if ($seen.ContainsKey($key) -or $row.Surface -notin $paths -or $row.Condition -notin $conditions -or
        $row.Sample -notmatch '^[1-9][0-9]*$' -or $row.Stable -notin 'yes','no') {
        throw "Duplicate or invalid opening $key"
    }
    $seen[$key] = $row.Source
    if (($row.RefreshMs -eq 'cached') -ne ($row.GateMs -eq 'cached')) {
        throw "A cache hit must mark both refresh and gate as cached in $key"
    }
}
foreach ($row in $opens) {
    $other = if ($row.Build -eq $builds[0]) { $builds[1] } else { $builds[0] }
    if ($seen["$other/$($row.Surface)/$($row.Condition)/$($row.Sample)"] -ne $row.Source) {
        throw "Unmatched opening or power source at $($row.Reference)"
    }
}
$summary = foreach ($build in $builds) {
    foreach ($surface in $paths) {
        foreach ($condition in $conditions) {
            $group = @($opens | Where-Object { $_.Build -eq $build -and $_.Surface -eq $surface -and $_.Condition -eq $condition })
            $minimum = if ($condition -eq 'warm') { 30 } else { 1 }
            if ($group.Count -lt $minimum) { throw "Need $minimum samples for $build/$surface/$condition" }
            $moving = @($group | Where-Object Stable -eq 'no').Count
            foreach ($field in 'FrameMs','ReadyMs','RefreshMs','GateMs','StallMs') {
                $values = @($group | ForEach-Object {
                    if ($field -in 'RefreshMs','GateMs' -and $_.$field -eq 'cached') { return }
                    Read-Measurement $_ $field
                } | Sort-Object)
                $n = $values.Count
                $p95 = if ($n) { $values[[math]::Ceiling(.95 * $n) - 1] }
                [pscustomobject]@{
                    Build=$build; Surface=$surface; Condition=$condition; Metric=$field; Samples=$n
                    P50=if ($n) { $values[[math]::Ceiling(.5 * $n) - 1] }
                    P95=$p95; Max=if ($n) { $values[-1] }; MovingTargets=$moving
                    WithinTarget=if ($surface -eq 'panel' -and $condition -eq 'warm' -and $field -eq 'FrameMs') {
                        $p95 -le 150 -and $moving -eq 0
                    }
                }
            }
        }
    }
}
$resources = foreach ($row in $costs) {
    Test-Observation $row
    $key = "$($row.Build)/$($row.Source)/$($row.State)"
    $seconds = Read-Measurement $row Seconds
    if ($seen.ContainsKey($key) -or $row.State -notin $states -or $seconds -le 0) { throw "Invalid resource run $key" }
    $seen[$key] = $seconds
    [pscustomobject]@{
        Build=$row.Build; Source=$row.Source; State=$row.State; Seconds=$seconds
        CpuPercentOfOneCore=100 * (Read-Measurement $row CpuSeconds) / $seconds
        WakeupsPerSecond=(Read-Measurement $row Wakeups) / $seconds
        CallsPerSecond=(Read-Measurement $row ProviderCalls) / $seconds
        WorkingSetMiB=Read-Measurement $row WorkingSetMiB
        BatteryWatts=Read-Measurement $row BatteryWatts
    }
}
foreach ($source in $sources) {
    foreach ($state in $states) {
        $duration = $seen["3.1.2/$source/$state"]
        if (!$duration -or $duration -ne $seen["3.2.0/$source/$state"]) {
            throw "Missing or unequal measurement windows for $source/$state"
        }
    }
}
$summary | Export-Csv -LiteralPath (Join-Path $Path 'timing-summary.csv') -NoTypeInformation
$resources | Export-Csv -LiteralPath (Join-Path $Path 'resource-summary.csv') -NoTypeInformation
$summary | Where-Object { $null -ne $_.WithinTarget }
