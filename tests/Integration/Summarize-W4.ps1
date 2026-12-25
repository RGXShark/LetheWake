#Requires -Version 7.2
param(
    [Parameter(Mandatory)][ValidatePattern('^[a-f0-9]{12}$')][string]$RunId
)
$ErrorActionPreference = 'Stop'
$dir = Join-Path $PSScriptRoot "../../artifacts/plugin-migration/live/$RunId"
$log = Get-Content -LiteralPath "$dir/run.txt" -Raw
if ($log -notmatch 'W4 requested Doris (4\.1\.3|4\.0\.8)') { throw 'missing_version' }
$version = $Matches[1]
if ($log -notmatch 'Runs=(\d+)') { throw 'missing_runs' }
$runs = [int]$Matches[1]
if ($runs -lt 3) { throw 'three_measured_runs_required' }
function Get-Median([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    if (!$sorted.Count) { throw 'no_samples' }
    $middle = $sorted.Count -shr 1
    if ($sorted.Count % 2) { return $sorted[$middle] }
    return ($sorted[$middle - 1] + $sorted[$middle]) / 2
}
$cases = @('1-None','4-None','4-Gzip')
if ($version -eq '4.1.3') { $cases += '4-Zstd' }
$summary = foreach ($case in $cases) {
    $files = foreach ($i in 0..$runs) {
        $path = Join-Path $dir "current/matrix-$i-$case.txt"
        if (!(Test-Path -LiteralPath $path)) { throw "missing_run $path" }
        $text = Get-Content -LiteralPath $path -Raw
        if ($text -notmatch '(?m)^.*(lw_perf_current_[a-f0-9]{8}\.json)\s*$') { throw "no_result $path" }
        $row = Get-Content -LiteralPath "$dir/current/$($Matches[1])" -Raw | ConvertFrom-Json
        if ("$($row.readerLimit)-$($row.compression)" -ne $case -or $row.batchRows -ne 50000 -or
            $row.writerLimit -ne $(if ($row.readerLimit -eq 1) { 1 } else { 2 }) -or
            !$row.target.StartsWith("lw_perf_$RunId.")) { throw "wrong_input $path" }
        if ($i -eq 0) {
            if (!$row.Success) { throw "warmup_failed $path" }
            continue
        }
        $row
    }
    $ok = @($files | Where-Object { $_.Success -and $_.loaded -eq 1000000 -and $_.badRows -eq 0 -and
        $_.sumId -eq 500000500000 -and $_.sumQty -eq 499500000 })
    if (!$ok.Count) { throw "all_failed $case" }
    $rate = Get-Median $ok.rowsPerSecond
    [pscustomobject]@{
        Version = $version
        Case = $case
        Runs = $runs
        FailureRate = ($runs - $ok.Count) / $runs
        MedianRowsPerSecond = [math]::Round($rate)
        MadRowsPerSecond = [math]::Round((Get-Median @($ok | ForEach-Object { [math]::Abs($_.rowsPerSecond - $rate) })))
        MedianSeconds = Get-Median $ok.seconds
        CpuSeconds = Get-Median $ok.cpuSeconds
        PeakMiB = Get-Median $ok.peakWorkingSetMiB
        PayloadBytes = Get-Median $ok.wireBytes
        MedianPutP95Ms = Get-Median $ok.putP95ms
        PeakQueue = ($ok.peakDepth | Measure-Object -Maximum).Maximum
    }
}
$summary | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$dir/matrix-summary.json"
$summary | Format-Table -AutoSize
if ($summary.FailureRate | Where-Object { $_ -gt 0 }) { throw 'measured_runs_failed' }
