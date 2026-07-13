param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$publishRoot = Join-Path $root "artifacts\publish\$Runtime"

function Require-Command {
    param([string]$Name)

    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "Required command '$Name' was not found. Publishing must be done on a development machine with the .NET SDK installed."
    }
}

function Publish-Project {
    param(
        [string]$Name,
        [string]$ProjectPath
    )

    $output = Join-Path $publishRoot $Name
    New-Item -ItemType Directory -Force -Path $output | Out-Null

    dotnet publish (Join-Path $root $ProjectPath) `
        --configuration $Configuration `
        --runtime $Runtime `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true `
        --output $output

    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed for $Name with exit code $LASTEXITCODE. Close any running executable in $output and retry."
    }
}

Require-Command "dotnet"

New-Item -ItemType Directory -Force -Path $publishRoot | Out-Null

Publish-Project "AgentDesktop" "src\PCRefresh.AgentDesktop\PCRefresh.AgentDesktop.csproj"
Publish-Project "Client" "src\PCRefresh.Client\PCRefresh.Client.csproj"

Write-Host "Self-contained publish completed:"
Write-Host $publishRoot
Write-Host ""
Write-Host "Run on old PC:"
Write-Host "  artifacts\publish\$Runtime\AgentDesktop\PCRefresh.AgentDesktop.exe"
Write-Host ""
Write-Host "Run on new PC:"
Write-Host "  artifacts\publish\$Runtime\Client\PCRefresh.Client.exe"
Write-Host ""
Write-Host "Audit logs are written locally on the new PC:"
Write-Host "  %LOCALAPPDATA%\PCRefresh\Logs\client-audit-YYYYMMDD.jsonl"

