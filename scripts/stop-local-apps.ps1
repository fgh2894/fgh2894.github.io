$ErrorActionPreference = "Stop"

$processNames = @(
    "PCRefresh.AgentDesktop",
    "PCRefresh.Client"
)

foreach ($name in $processNames) {
    $processes = Get-Process -Name $name -ErrorAction SilentlyContinue
    foreach ($process in $processes) {
        Write-Host "Stopping $($process.ProcessName) pid=$($process.Id)"
        Stop-Process -Id $process.Id -Force
    }
}

Write-Host "PC Refresh local test processes stopped."
