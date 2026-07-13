param(
    [string]$Runtime = "win-x64",
    [string]$Version = "0.2.2",
    [string]$OutputRoot = "",
    [switch]$PublishFirst
)

$ErrorActionPreference = "Stop"

$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$publishRoot = Join-Path $root "artifacts\publish\$Runtime"
$deliveryRoot = if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    Join-Path $root "artifacts\delivery"
}
else {
    $OutputRoot
}

function Assert-Path {
    param([string]$Path)

    if (-not (Test-Path $Path)) {
        throw "Required path not found: $Path"
    }
}

function Copy-Directory {
    param(
        [string]$Source,
        [string]$Destination
    )

    Assert-Path $Source
    New-Item -ItemType Directory -Force -Path $Destination | Out-Null
    Copy-Item -Path (Join-Path $Source "*") -Destination $Destination -Recurse -Force
}

function Copy-FileIfExists {
    param(
        [string]$Source,
        [string]$Destination
    )

    if (Test-Path $Source) {
        Copy-Item -Path $Source -Destination $Destination -Force
    }
}

if ($PublishFirst) {
    & powershell -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "publish-self-contained.ps1") -Runtime $Runtime
    if ($LASTEXITCODE -ne 0) {
        throw "Publish failed with exit code $LASTEXITCODE."
    }
}

Assert-Path (Join-Path $publishRoot "AgentDesktop\PCRefresh.AgentDesktop.exe")
Assert-Path (Join-Path $publishRoot "Client\PCRefresh.Client.exe")

$timestamp = Get-Date -Format "yyyyMMdd-HHmmss"
$packageRoot = Join-Path $deliveryRoot "PCRefresh-$Version-$timestamp"

if (Test-Path $packageRoot) {
    Remove-Item -LiteralPath $packageRoot -Recurse -Force
}

New-Item -ItemType Directory -Force -Path $packageRoot | Out-Null

Copy-Directory (Join-Path $publishRoot "AgentDesktop") (Join-Path $packageRoot "OldPC-AgentDesktop")
Copy-Directory (Join-Path $publishRoot "Client") (Join-Path $packageRoot "NewPC-Client")

$scriptsTarget = Join-Path $packageRoot "scripts"
New-Item -ItemType Directory -Force -Path $scriptsTarget | Out-Null
$scriptNames = @(
    "configure-firewall.ps1",
    "configure-firewall.cmd",
    "remove-firewall.ps1",
    "remove-firewall.cmd",
    "validate-deployment.ps1",
    "validate-deployment.cmd"
)

foreach ($name in $scriptNames) {
    Copy-FileIfExists (Join-Path $PSScriptRoot $name) (Join-Path $scriptsTarget $name)
}

$docsTarget = Join-Path $packageRoot "docs"
New-Item -ItemType Directory -Force -Path $docsTarget | Out-Null
Get-ChildItem -Path $root -Filter "*.md" -File | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination (Join-Path $docsTarget $_.Name) -Force
}

$generatedAt = Get-Date -Format "yyyy-MM-dd HH:mm:ss"
$quickStart = @'
# PC Refresh Field Quick Start

Version: {{VERSION}}
Generated: {{GENERATED_AT}}

## Package layout

- OldPC-AgentDesktop: old-computer status UI with embedded Agent API.
- NewPC-Client: run on the new computer.
- scripts: firewall and validation scripts. No service install/uninstall scripts are shipped.
- docs: operation manual, acceptance checklist, and project records.

## Run on the old computer

```text
OldPC-AgentDesktop\PCRefresh.AgentDesktop.exe
```

Open the Agent firewall port:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\configure-firewall.ps1
```

## Run the new-PC client

Run:

```text
NewPC-Client\PCRefresh.Client.exe
```

Agent URL:

```text
http://OLD-PC-IP:9527
```

Local audit log:

```text
%LOCALAPPDATA%\PCRefresh\Logs\client-audit-YYYYMMDD.jsonl
```

## Validate

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\validate-deployment.ps1
```

See the docs folder for the full Chinese operation guide, acceptance checklist, and project records.
'@

$quickStart = $quickStart.Replace("{{VERSION}}", $Version).Replace("{{GENERATED_AT}}", $generatedAt)

Set-Content -Path (Join-Path $packageRoot "Field-Quick-Start.md") -Value $quickStart -Encoding UTF8

Write-Host "Delivery package created:"
Write-Host $packageRoot

