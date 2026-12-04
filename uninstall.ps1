[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"

$geminiConfigDir = Join-Path $env:USERPROFILE ".gemini\config"
$skillDest = Join-Path $geminiConfigDir "skills\solidworks-autonomous-cad"
$mcpConfigPath = Join-Path $geminiConfigDir "mcp_config.json"
$localAppDir = Join-Path $env:LOCALAPPDATA "SolidWorks-Agent"

if (Test-Path $skillDest) {
    Remove-Item $skillDest -Recurse -Force
    Write-Host "[OK] Skill kaldirildi: $skillDest" -ForegroundColor Green
} else {
    Write-Host "[BILGI] Skill zaten kurulu degil: $skillDest" -ForegroundColor Yellow
}

if (Test-Path $mcpConfigPath) {
    $rawJson = [System.IO.File]::ReadAllText($mcpConfigPath, [System.Text.Encoding]::UTF8)
    if (-not [string]::IsNullOrWhiteSpace($rawJson)) {
        $configObj = $rawJson | ConvertFrom-Json
        if ($configObj.mcpServers -and ($configObj.mcpServers.PSObject.Properties.Name -contains "solidworks-mcp")) {
            $configObj.mcpServers.PSObject.Properties.Remove("solidworks-mcp")
            $jsonOut = $configObj | ConvertTo-Json -Depth 20
            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
            [System.IO.File]::WriteAllText($mcpConfigPath, $jsonOut + [Environment]::NewLine, $utf8NoBom)
            Write-Host "[OK] solidworks-mcp kaydi kaldirildi: $mcpConfigPath" -ForegroundColor Green
        } else {
            Write-Host "[BILGI] mcp_config.json icinde solidworks-mcp kaydi bulunamadi." -ForegroundColor Yellow
        }
    }
}

if (Test-Path $localAppDir) {
    Write-Host "[BILGI] Kalici runtime dizini duruyor (isterseniz silebilirsiniz): $localAppDir" -ForegroundColor Yellow
}
