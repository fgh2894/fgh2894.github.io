param(
    [int]$AgentPort = 9527,
    [string]$RemoteAddress = "LocalSubnet"
)

$ErrorActionPreference = "Stop"

$agentRuleName = "PC Refresh Agent Inbound"

function Test-Admin {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Require-Admin {
    if (-not (Test-Admin)) {
        throw "This script must be run from an elevated PowerShell window."
    }
}

function Add-OrUpdateFirewallRule {
    param(
        [string]$Name,
        [string]$DisplayName,
        [int]$Port,
        [string]$RemoteAddress
    )

    $existing = Get-NetFirewallRule -Name $Name -ErrorAction SilentlyContinue
    if ($existing) {
        Set-NetFirewallRule -Name $Name -Enabled True -Profile Domain,Private -RemoteAddress $RemoteAddress | Out-Null
        Set-NetFirewallPortFilter -AssociatedNetFirewallRule $existing -Protocol TCP -LocalPort $Port | Out-Null
        Write-Host "Updated firewall rule: $DisplayName -> TCP $Port, remote $RemoteAddress"
        return
    }

    New-NetFirewallRule `
        -Name $Name `
        -DisplayName $DisplayName `
        -Direction Inbound `
        -Action Allow `
        -Protocol TCP `
        -LocalPort $Port `
        -Profile Domain,Private `
        -RemoteAddress $RemoteAddress | Out-Null

    Write-Host "Created firewall rule: $DisplayName -> TCP $Port, remote $RemoteAddress"
}

Require-Admin

Add-OrUpdateFirewallRule `
    -Name $agentRuleName `
    -DisplayName $agentRuleName `
    -Port $AgentPort `
    -RemoteAddress $RemoteAddress

Write-Host "Firewall configuration completed."
