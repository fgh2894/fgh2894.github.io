$ErrorActionPreference = "Stop"

$ruleNames = @("PC Refresh Agent Inbound")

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

Require-Admin

foreach ($name in $ruleNames) {
    $rule = Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
    if ($rule) {
        Remove-NetFirewallRule -Name $name
        Write-Host "Removed firewall rule: $name"
    }
    else {
        Write-Host "Firewall rule not found: $name"
    }
}

Write-Host "Firewall cleanup completed."
