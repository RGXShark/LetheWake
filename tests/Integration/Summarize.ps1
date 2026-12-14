#Requires -Version 7.2
[CmdletBinding()]
param([Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{12}$')][string] $RunId)
$ErrorActionPreference = 'Stop'
$dir = Join-Path $PSScriptRoot "../../artifacts/plugin-migration/live/$RunId"

function Get-Median([double[]] $Values) {
    $sorted = @($Values | Sort-Object)
    $size = $sorted.Length
    if ($size -eq 0) { throw 'no_measurements' }
    if ($size % 2) { return $sorted[($size-1)/2] }
    return ($sorted[($size/2)-1] + $sorted[$size/2]) / 2
}

$rows = foreach ($variant in 'baseline','current') {
    if (!(Test-Path -LiteralPath "$dir/$variant")) { continue }
    foreach ($log in Get-ChildItem -LiteralPath "$dir/$variant" -Filter '*.txt') {
        if ($log.BaseName -notmatch '^(baseline|current|transform|wide-(?:plain|builtin|external))-(\d+)$') { continue }
        $mode = $Matches[1]
        $round = [int]$Matches[2]
        $file = Split-Path -Leaf (Get-Content -LiteralPath $log.FullName -Tail 1)
        if ($mode.StartsWith('wide-')) {
            if ($file -notmatch '^wide_(plain|builtin|external)_[a-f0-9]{8}\.json$') { throw "missing_metric_file $log" }
            $data = Get-Content -LiteralPath "$dir/$variant/$file" -Raw | ConvertFrom-Json
            if (!$data.success -or $data.rows -ne 500000 -or $data.columnCount -ne 12 -or "wide-$($data.mode)" -ne $mode) {
                throw "invalid_wide_measurement $log"
            }
            [pscustomobject]@{
                mode = $mode; round = $round; utc = $data.utc; dll = $data.version; file = "$variant/$file"
                seconds = $data.seconds; rowsPerSecond = $data.rowsPerSecond; peakMiB = $data.peakMiB
                allocatedMiB = $data.allocatedMiB; putP95ms = $data.putP95ms; fullRowSha256 = $data.fullRowSha256
                puts = $data.httpPuts; parallelPuts = $data.parallelPuts; pluginDigest = $data.digest
            }
            continue
        }
        if ($file -notmatch '^lw_perf_(baseline|current|transform)_[a-f0-9]{8}\.json$') { throw "missing_metric_file $log" }
        $data = Get-Content -LiteralPath "$dir/$variant/$file" -Raw | ConvertFrom-Json
        if (!$data.Success -or $data.loaded -ne 10000000 -or $data.badRows -ne 0 -or $data.mode -ne $mode -or
            $data.sumId -ne 50000005000000 -or $data.sumQty -ne 4995000000 -or $data.artificialWriteDelayMs -ne 0) {
            throw "invalid_measurement $log"
        }
        [pscustomobject]@{
            mode = $mode; round = $round; utc = $data.utc; dll = $data.version; file = "$variant/$file"
            seconds = $data.seconds; rowsPerSecond = $data.rowsPerSecond; peakMiB = $data.peakWorkingSetMiB
            allocatedMiB = $data.allocatedMiB; putP95ms = $data.putP95ms
            puts = $data.httpPuts; parallelPuts = $data.maxParallelPuts; sourceQueries = $data.maxActiveMySqlQueries
        }
    }
}
if (!$rows) { throw 'no_completed_measured_runs' }
$summary = foreach ($group in $rows | Group-Object mode) {
    $samples = $group.Group
    if (($samples.dll | Sort-Object -Unique | Measure-Object).Count -ne 1) { throw 'different_assemblies_in_series' }
    [pscustomobject]@{
        mode = $group.Name; measurements = $group.Count; version = $samples[0].dll
        seconds = Get-Median $samples.seconds; rowsPerSecond = Get-Median $samples.rowsPerSecond
        peakMiB = ($samples.peakMiB | Measure-Object -Maximum).Maximum
        allocatedMiB = Get-Median $samples.allocatedMiB; putP95ms = Get-Median $samples.putP95ms
    }
}
$baseline = $summary | Where-Object mode -eq 'baseline'
$current = $summary | Where-Object mode -eq 'current'
$delta = if ($baseline -and $current) {
    [pscustomobject]@{
        throughputPercent = 100 * ($current.rowsPerSecond / $baseline.rowsPerSecond - 1)
        workingSetPercent = 100 * ($current.peakMiB / $baseline.peakMiB - 1)
        putP95Percent = 100 * ($current.putP95ms / $baseline.putP95ms - 1)
    }
}
[pscustomobject]@{
    id = $RunId; samples = @($rows | Sort-Object utc); summary = @($summary); currentVsBaseline = $delta
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath "$dir/summary.json"
$summary | Format-Table -AutoSize -Property mode,measurements,seconds,rowsPerSecond,peakMiB,allocatedMiB,putP95ms
$delta | Format-List
