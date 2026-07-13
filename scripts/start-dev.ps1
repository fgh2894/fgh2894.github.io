param(
    [int]$AgentPort = 9527
)

$ErrorActionPreference = "Stop"

$root = Resolve-Path (Join-Path $PSScriptRoot "..")

function Require-Command {
    param([string]$Name)

    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "Required command '$Name' was not found. Install .NET SDK on the development machine, or use scripts\publish-self-contained.ps1 and run the published exe files."
    }
}

function Start-ProjectWindow {
    param(
        [string]$Title,
        [string]$Command
    )

    $encodedTitle = $Title.Replace("'", "''")
    $encodedCommand = $Command.Replace("'", "''")
    $script = "Set-Location '$root'; `$Host.UI.RawUI.WindowTitle = '$encodedTitle'; $encodedCommand; Read-Host 'Press Enter to close'"

    Start-Process powershell -ArgumentList @(
        "-NoExit",
        "-ExecutionPolicy", "Bypass",
        "-Command", $script
    )
}

Require-Command "dotnet"

Start-ProjectWindow "PCRefresh AgentDesktop" "dotnet run --project src\PCRefresh.AgentDesktop\PCRefresh.AgentDesktop.csproj"
Start-ProjectWindow "PCRefresh Client" "dotnet run --project src\PCRefresh.Client\PCRefresh.Client.csproj"

Write-Host "Started PC Refresh development apps."
Write-Host "Agent:   embedded in AgentDesktop, default http://127.0.0.1:$AgentPort"
Write-Host "Pairing: shown in the AgentDesktop window or GET /pairing-code."
Write-Host "Audit:   %LOCALAPPDATA%\PCRefresh\Logs\client-audit-YYYYMMDD.jsonl"
