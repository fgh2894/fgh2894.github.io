param(
    [string]$AgentUrl = "http://127.0.0.1:9527"
)

$ErrorActionPreference = "Stop"

function Test-Service {
    param(
        [string]$Name,
        [string]$Url
    )

    Write-Host "Testing ${Name}: $Url/health"

    try {
        $response = Invoke-RestMethod -Uri "$Url/health" -TimeoutSec 5
        Write-Host "$Name OK"
        $response | ConvertTo-Json -Depth 5
    }
    catch {
        Write-Host "$Name FAILED"
        Write-Host $_.Exception.Message
    }

    Write-Host ""
}

Test-Service "Agent" $AgentUrl
Write-Host "Client audit logs are local files under %LOCALAPPDATA%\PCRefresh\Logs."
