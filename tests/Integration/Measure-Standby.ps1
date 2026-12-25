#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$Config,
    [Parameter(Mandatory)][string]$Table,
    [ValidateRange(1,3600)][int]$Samples = 3,
    [ValidateRange(1,3600)][int]$IntervalSeconds = 10,
    [string]$Output = "dg-$([guid]::NewGuid().ToString('N')).jsonl"
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
if (Test-Path -LiteralPath $Output) { throw 'output_exists' }
$stream = [IO.File]::Open([IO.Path]::GetFullPath($Output),'CreateNew','Write','None')
$writer = [IO.StreamWriter]::new($stream)
$failed = $false
try {
    foreach ($index in 1..$Samples) {
        $raw = & $Cli recovery dg-probe --config $Config --table $Table 2>$null
        $code = $LASTEXITCODE
        $observation = $null
        if ($raw) {
            $observation = ($raw -join [Environment]::NewLine) | ConvertFrom-Json |
                Select-Object observedAtUtc,databaseRole,isReadOnly,replicationLagSeconds,visibilityLagSeconds,
                    permissionDenied,boundaryProved,hasSequenceColumn,dedicatedMlog,sourceLogCleanupAllowed,standbyObserved
        }
        if ($code -ne 0 -or !$observation.standbyObserved -or $observation.sourceLogCleanupAllowed) { $failed = $true }
        $writer.WriteLine((@{sample=$index;exitCode=$code;facts=$observation;acceptance='not_evaluated'} | ConvertTo-Json -Depth 4 -Compress))
        $writer.Flush()
        if ($index -lt $Samples) { Start-Sleep -Seconds $IntervalSeconds }
    }
} finally { $writer.Dispose() }
if ($failed) { throw 'standby_not_verified' }
