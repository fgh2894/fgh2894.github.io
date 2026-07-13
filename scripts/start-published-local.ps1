param(
    [string]$Runtime = "win-x64",
    [int]$AgentPort = 9527
)

$ErrorActionPreference = "Stop"

$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$publishRoot = Join-Path $root "artifacts\publish\$Runtime"

$agentDesktopExe = Join-Path $publishRoot "AgentDesktop\PCRefresh.AgentDesktop.exe"
$clientExe = Join-Path $publishRoot "Client\PCRefresh.Client.exe"

foreach ($exe in @($agentDesktopExe, $clientExe)) {
    if (-not (Test-Path $exe)) {
        throw "Published executable not found: $exe. Run scripts\publish-self-contained.ps1 first."
    }
}

function Start-AppWindow {
    param(
        [string]$Title,
        [string]$ExePath,
        [string]$Arguments = ""
    )

    Start-Process powershell -ArgumentList @(
        "-NoExit",
        "-ExecutionPolicy", "Bypass",
        "-Command",
        "`$Host.UI.RawUI.WindowTitle = '$Title'; & '$ExePath' $Arguments; Read-Host 'Press Enter to close'"
    )
}

Start-AppWindow "PCRefresh AgentDesktop Published" $agentDesktopExe
Start-AppWindow "PCRefresh Client Published" $clientExe

Write-Host "Started published PC Refresh apps."
Write-Host "Agent:   embedded in AgentDesktop, default http://127.0.0.1:$AgentPort"
Write-Host "Pairing: shown in the AgentDesktop window or GET /pairing-code."
Write-Host "Audit:   %LOCALAPPDATA%\PCRefresh\Logs\client-audit-YYYYMMDD.jsonl"
