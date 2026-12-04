[CmdletBinding()]
param(
    [string]$SolidWorksPath,
    [switch]$Rebuild,
    [switch]$RefreshInterop,
    [switch]$UseCurrentFolder,
    [switch]$SkipCliTest
)

$ErrorActionPreference = "Stop"

$sourceRoot = $PSScriptRoot
$installRoot = if ($UseCurrentFolder) { $sourceRoot } else { Join-Path $env:LOCALAPPDATA "SolidWorks-Agent" }

$binDir = Join-Path $installRoot "bin"
$libDir = Join-Path $installRoot "lib"
$exePath = Join-Path $binDir "SolidWorksMcpServer.exe"
$buildScript = Join-Path $installRoot "build.ps1"

$skillSrc = Join-Path $sourceRoot ".agents\skills\solidworks-autonomous-cad"
$geminiConfigDir = Join-Path $env:USERPROFILE ".gemini\config"
$skillsDestRoot = Join-Path $geminiConfigDir "skills"
$skillDest = Join-Path $skillsDestRoot "solidworks-autonomous-cad"
$mcpConfigPath = Join-Path $geminiConfigDir "mcp_config.json"

$requiredInteropDlls = @(
    "SolidWorks.Interop.sldworks.dll",
    "SolidWorks.Interop.swconst.dll",
    "SolidWorks.Interop.swcommands.dll",
    "SolidWorks.Interop.swpublished.dll"
)

function Find-SolidWorksFolder {
    param([string]$ExplicitPath)

    if ($ExplicitPath) {
        if (Test-Path (Join-Path $ExplicitPath "SLDWORKS.exe")) {
            return @{ Folder = $ExplicitPath; Version = "Manual" }
        }
        if (Test-Path (Join-Path $ExplicitPath "api\redist\SolidWorks.Interop.sldworks.dll")) {
            return @{ Folder = $ExplicitPath; Version = "Manual" }
        }
        throw "Belirtilen -SolidWorksPath konumunda SolidWorks bulunamadi: $ExplicitPath"
    }

    # 1. Registry Setup keys (HKLM:\SOFTWARE\SolidWorks\SolidWorks *\Setup)
    $swKeys = Get-ChildItem "HKLM:\SOFTWARE\SolidWorks" -ErrorAction SilentlyContinue | Where-Object { $_.PSChildName -like "SolidWorks *" }
    if ($swKeys) {
        foreach ($k in ($swKeys | Sort-Object PSChildName -Descending)) {
            $setupProps = Get-ItemProperty "$($k.PSPath)\Setup" -ErrorAction SilentlyContinue
            if ($setupProps -and $setupProps."SolidWorks Folder" -and (Test-Path $setupProps."SolidWorks Folder")) {
                return @{ Folder = $setupProps."SolidWorks Folder"; Version = $k.PSChildName }
            }
        }
    }

    # 2. COM ProgID LocalServer32 fallback
    $clsidObj = Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\SldWorks.Application\CLSID" -ErrorAction SilentlyContinue
    if ($clsidObj -and $clsidObj."(default)") {
        $clsid = $clsidObj."(default)"
        $srvProps = Get-ItemProperty "Registry::HKEY_CLASSES_ROOT\CLSID\$clsid\LocalServer32" -ErrorAction SilentlyContinue
        if ($srvProps -and $srvProps."(default)") {
            $rawCmd = $srvProps."(default)".Trim('"').Split('"')[0]
            if ($rawCmd -match '(?i)(.+?\\SLDWORKS\.exe)') {
                $dir = Split-Path $Matches[1] -Parent
                if (Test-Path $dir) {
                    return @{ Folder = $dir; Version = "COM" }
                }
            }
        }
    }

    # 3. Common install directory fallback
    $candidates = @(
        "C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS",
        "D:\Program Files\SOLIDWORKS Corp\SOLIDWORKS"
    )
    $corpDirs = Get-ChildItem "C:\Program Files\SOLIDWORKS Corp" -Directory -ErrorAction SilentlyContinue
    if ($corpDirs) {
        $candidates += $corpDirs.FullName
    }
    foreach ($cand in $candidates) {
        if ((Test-Path (Join-Path $cand "api\redist\SolidWorks.Interop.sldworks.dll")) -or (Test-Path (Join-Path $cand "SolidWorks.Interop.sldworks.dll"))) {
            return @{ Folder = $cand; Version = "Auto" }
        }
    }

    return $null
}

Write-Host "=== SolidWorks Autonomous CAD - Antigravity Kurulumu ===" -ForegroundColor Cyan

# 1. Locate local SolidWorks installation
$swInfo = Find-SolidWorksFolder -ExplicitPath $SolidWorksPath
$swFolder = if ($swInfo) { $swInfo.Folder } else { $null }
$swVersionName = if ($swInfo) { $swInfo.Version } else { $null }

if ($swFolder) {
    Write-Host "[OK] SolidWorks bulundu ($swVersionName): $swFolder" -ForegroundColor Green
} else {
    Write-Warning "Bu bilgisayarda kurulu SolidWorks klasoru otomatik tespit edilemedi."
}

# 2. Copy source & build files to permanent installRoot (unless -UseCurrentFolder)
if (-not $UseCurrentFolder) {
    New-Item -ItemType Directory -Path $installRoot -Force | Out-Null
    foreach ($dirName in @("src")) {
        $srcSub = Join-Path $sourceRoot $dirName
        $dstSub = Join-Path $installRoot $dirName
        if (Test-Path $srcSub) {
            New-Item -ItemType Directory -Path $dstSub -Force | Out-Null
            Get-ChildItem $srcSub -File | ForEach-Object {
                Copy-Item $_.FullName (Join-Path $dstSub $_.Name) -Force
            }
        }
    }
    foreach ($fileName in @("build.ps1", "SolidWorksMcpServer.csproj")) {
        $srcFile = Join-Path $sourceRoot $fileName
        if (Test-Path $srcFile) {
            Copy-Item $srcFile (Join-Path $installRoot $fileName) -Force
        }
    }
    Write-Host "[OK] Kaynak ve derleme dosyalari hazirlandi: $installRoot" -ForegroundColor Green
}

# 3. Copy Interop DLLs from user's own SolidWorks installation when needed or requested
New-Item -ItemType Directory -Path $libDir -Force | Out-Null
New-Item -ItemType Directory -Path $binDir -Force | Out-Null

$missingLibDll = $false
foreach ($dll in $requiredInteropDlls) {
    if (-not (Test-Path (Join-Path $libDir $dll))) {
        $missingLibDll = $true
        break
    }
}

$missingBinDll = $false
foreach ($dll in $requiredInteropDlls) {
    if (-not (Test-Path (Join-Path $binDir $dll))) {
        $missingBinDll = $true
        break
    }
}

if ($RefreshInterop -or $missingLibDll -or $missingBinDll) {
    if (-not $swFolder) {
        throw "SolidWorks Interop DLL'leri alinamadi cunku SolidWorks kurulum klasoru bulunamadi. SolidWorks kuruluysa klasor yolunu vererek tekrar deneyin: .\install.ps1 -SolidWorksPath 'C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS'"
    }

    $redistDir = Join-Path $swFolder "api\redist"
    if (-not (Test-Path $redistDir)) {
        $redistDir = $swFolder
    }

    foreach ($dll in $requiredInteropDlls) {
        $srcDll = Join-Path $redistDir $dll
        if (-not (Test-Path $srcDll)) {
            $fallbackDll = Join-Path $swFolder $dll
            if (Test-Path $fallbackDll) {
                $srcDll = $fallbackDll
            } else {
                throw "SolidWorks icinde gerekli Interop DLL bulunamadi: $srcDll"
            }
        }
        $dstLib = Join-Path $libDir $dll
        if (-not (Test-Path $dstLib) -or ((Get-FileHash $srcDll -Algorithm SHA256).Hash -ne (Get-FileHash $dstLib -Algorithm SHA256).Hash)) {
            Copy-Item $srcDll $dstLib -Force
        }
        $dstBin = Join-Path $binDir $dll
        if (-not (Test-Path $dstBin) -or ((Get-FileHash $srcDll -Algorithm SHA256).Hash -ne (Get-FileHash $dstBin -Algorithm SHA256).Hash)) {
            Copy-Item $srcDll $dstBin -Force
        }
    }
    Write-Host "[OK] SolidWorks Interop DLL'leri yerel SolidWorks kurulumundan alindi." -ForegroundColor Green
    $Rebuild = $true
}

# 4. Compile SolidWorksMcpServer.exe using local .NET Framework 4.8 csc.exe
if ($Rebuild -or -not (Test-Path $exePath)) {
    Write-Host "SolidWorksMcpServer.exe yerel SolidWorks API'si ile derleniyor..." -ForegroundColor Yellow
    & powershell -NoProfile -ExecutionPolicy Bypass -File $buildScript
    if ($LASTEXITCODE -ne 0) {
        throw "Derleme basarisiz oldu (exit code: $LASTEXITCODE)."
    }
}

if (-not (Test-Path $exePath)) {
    throw "SolidWorksMcpServer.exe olusturulamadi: $exePath"
}
Write-Host "[OK] MCP sunucusu hazir: $exePath" -ForegroundColor Green

# 5. Install skill globally to ~/.gemini/config/skills/solidworks-autonomous-cad
if (-not (Test-Path (Join-Path $skillSrc "SKILL.md"))) {
    throw "Skill kaynagi bulunamadi: $skillSrc"
}
New-Item -ItemType Directory -Path $skillsDestRoot -Force | Out-Null
if (Test-Path $skillDest) {
    Remove-Item $skillDest -Recurse -Force
}
Copy-Item $skillSrc $skillDest -Recurse -Force
Write-Host "[OK] Skill global Antigravity dizinine kuruldu: $skillDest" -ForegroundColor Green

# 6. Merge solidworks-mcp into ~/.gemini/config/mcp_config.json (UTF-8 without BOM)
New-Item -ItemType Directory -Path $geminiConfigDir -Force | Out-Null
$configObj = $null
if (Test-Path $mcpConfigPath) {
    $rawJson = [System.IO.File]::ReadAllText($mcpConfigPath, [System.Text.Encoding]::UTF8)
    if (-not [string]::IsNullOrWhiteSpace($rawJson)) {
        $configObj = $rawJson | ConvertFrom-Json
    }
}

if ($null -eq $configObj) {
    $configObj = [PSCustomObject]@{}
}

if (-not ($configObj.PSObject.Properties.Name -contains "mcpServers") -or $null -eq $configObj.mcpServers) {
    $configObj | Add-Member -NotePropertyName "mcpServers" -NotePropertyValue ([PSCustomObject]@{}) -Force
}

$serverEntry = [PSCustomObject]@{
    command = $exePath
    args    = @("--mcp", "--v4")
}

$configObj.mcpServers | Add-Member -NotePropertyName "solidworks-mcp" -NotePropertyValue $serverEntry -Force

$jsonOut = $configObj | ConvertTo-Json -Depth 20
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllText($mcpConfigPath, $jsonOut + [Environment]::NewLine, $utf8NoBom)
Write-Host "[OK] MCP sunucusu kaydedildi: $mcpConfigPath" -ForegroundColor Green

# Ensure output and logs directories exist
New-Item -ItemType Directory -Path (Join-Path $installRoot "output") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $installRoot "logs") -Force | Out-Null

# 7. Non-destructive CLI smoke test
if (-not $SkipCliTest) {
    Write-Host "CLI dogrulamasi calistiriliyor..." -ForegroundColor Yellow
    $cliJson = & $exePath --cli detect_solidworks '{"connect_com":false,"start_if_not_running":false}'
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "CLI testi hata kodu dondurdu ($LASTEXITCODE)."
    } else {
        Write-Host "[OK] CLI yaniti: $cliJson" -ForegroundColor Green
    }
}

Write-Host ""
Write-Host "Kurulum tamamlandi!" -ForegroundColor Cyan
Write-Host "Sonraki adimlar:" -ForegroundColor White
Write-Host "  1. Antigravity uygulamasini / IDE'yi yeniden baslatin (veya yeni bir sohbet acin)."
Write-Host "  2. SolidWorks'u acin ve Antigravity'de ornegin su komutu deneyin:"
Write-Host "     'SolidWorks oturumunu kontrol et ve On Duzlemde 50x50x50 mm bir kup olustur.'"
