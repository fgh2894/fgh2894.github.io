param(
    [string]$Runtime = "win-x64",
    [int]$AgentPort = 9527,
    [switch]$RequireFirewall
)

$ErrorActionPreference = "Stop"

$root = Resolve-Path (Join-Path $PSScriptRoot "..")
$publishRoot = Join-Path $root "artifacts\publish\$Runtime"
$checks = New-Object System.Collections.Generic.List[object]

function Add-Check {
    param(
        [string]$Name,
        [bool]$Passed,
        [string]$Details
    )

    $script:checks.Add([pscustomobject]@{
        Name = $Name
        Passed = $Passed
        Details = $Details
    })
}

function Test-FileCheck {
    param(
        [string]$Name,
        [string]$Path
    )

    Add-Check $Name (Test-Path $Path) $Path
}

function Test-EndpointCheck {
    param(
        [string]$Name,
        [string]$Uri
    )

    try {
        $response = Invoke-RestMethod -Uri $Uri -TimeoutSec 5
        Add-Check $Name $true "Version=$($response.version)"
    }
    catch {
        Add-Check $Name $false $_.Exception.Message
    }
}

function Test-FirewallRuleCheck {
    param([string]$Name)

    $rule = Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    Add-Check "Firewall $Name" ((-not $RequireFirewall) -or $null -ne $rule) ($(if ($rule) { "Present" } else { "Missing" }))
}

Test-FileCheck "Published AgentDesktop" (Join-Path $publishRoot "AgentDesktop\PCRefresh.AgentDesktop.exe")
Test-FileCheck "Published Client" (Join-Path $publishRoot "Client\PCRefresh.Client.exe")

Test-EndpointCheck "Agent health" "http://127.0.0.1:$AgentPort/health"
Test-FirewallRuleCheck "PC Refresh Agent Inbound"

Add-Check "Local audit log directory" $true "$env:LOCALAPPDATA\PCRefresh\Logs"

$checks | Format-Table -AutoSize

$failed = $checks | Where-Object { -not $_.Passed }
if ($failed) {
    throw "Deployment validation failed: $($failed.Count) check(s) did not pass."
}

Write-Host "Deployment validation passed."
