#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Log,
    [ValidateRange(0,100)][double] $LimitPercent = 10
)
$ErrorActionPreference = 'Stop'
# Recompute from raw samples. Ignore the program's own median and warmups.
$rounds = @(Get-Content -LiteralPath $Log | Where-Object { $_.StartsWith('{"mode":') } |
    ForEach-Object { $_ | ConvertFrom-Json } | Where-Object { $_.round -ne 0 })
if ($rounds.Count -ne 12) { throw 'comparison_incomplete' }
$baseline = 0
$failed = $false
foreach ($mode in 'baseline','other','same','cli') {
    $cases = @($rounds | Where-Object mode -EQ $mode | Sort-Object round)
    if (($cases.round -join ',') -ne '1,2,3') { throw "rounds_invalid $mode" }
    $samples = foreach ($case in $cases) {
        $raw = @($case.latency | Sort-Object)
        if ($raw.Count -ne 32 -or $raw[0] -le 0 -or $case.rejected -ne 0) { throw "invalid_samples $mode" }
        if ($raw[30] -ne $case.p95 -or $raw[31] -ne $case.p99) { throw "quantile_mismatch $mode" }
        [pscustomobject]@{ P95 = $raw[30]; P99 = $raw[31] }
    }
    $p95 = ($samples.P95 | Sort-Object)[1]
    if ($mode -eq 'baseline') { $baseline = $p95 }
    $ratio = ($p95 / $baseline - 1) * 100
    $pass = $ratio -le $LimitPercent + 1e-9
    if (!$pass) { $failed = $true }
    [pscustomobject]@{
        Mode = $mode
        MedianP95Ms = $p95
        MedianP99Ms = ($samples.P99 | Sort-Object)[1]
        GrowthPercent = [Math]::Round($ratio,2)
        PeakWorkingSetBytes = ($cases.peakBytes | Measure-Object -Maximum).Maximum
        MaxElapsedMs = ($cases.totalMs | Measure-Object -Maximum).Maximum
        MeetsLatencyTarget = $pass
    }
}
if ($failed) { exit 1 }
exit 0
