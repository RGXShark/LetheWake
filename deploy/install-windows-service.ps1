param(
    [string]$ServiceName = "LetheWakeDaemon",
    [string]$ExePath = "C:\opt\lethewake\lethewake.exe",
    [string]$ConfigPath = "C:\opt\lethewake\lethewake.json",
    [int]$IntervalSeconds = 60,
    [int]$InspectMinutes = 30
)

$ErrorActionPreference = "Stop"
if (-not (Test-Path $ExePath)) {
    throw "LetheWake executable not found: $ExePath"
}

$args = "daemon --config `"$ConfigPath`" --interval-seconds $IntervalSeconds --inspect-minutes $InspectMinutes"
Write-Host "Registering scheduled/background runner for $ServiceName..."
Write-Host "Command: `"$ExePath`" $args"
Write-Host "Tip: Use NSSM (`nssm install $ServiceName `"$ExePath`" $args`) or Windows Task Scheduler for restart-on-failure hosting."
