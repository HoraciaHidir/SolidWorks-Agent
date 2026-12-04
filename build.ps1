$ErrorActionPreference = "Stop"
$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw ".NET Framework 4.8 C# derleyicisi bulunamadi: $csc"
}

$binDir = Join-Path $PSScriptRoot "bin"
$libDir = Join-Path $PSScriptRoot "lib"
New-Item -ItemType Directory -Path $binDir -Force | Out-Null

$outExe = Join-Path $binDir "SolidWorksMcpServer.exe"

Get-ChildItem "$binDir\*.old.exe" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue
}

if (Test-Path $outExe) {
    $stamp = Get-Date -Format "yyyyMMdd_HHmmss_fff"
    $oldExe = Join-Path $binDir "SolidWorksMcpServer_$stamp.old.exe"
    Move-Item $outExe $oldExe -Force -ErrorAction SilentlyContinue
}

$requiredDlls = @(
    "SolidWorks.Interop.sldworks.dll",
    "SolidWorks.Interop.swconst.dll",
    "SolidWorks.Interop.swpublished.dll",
    "SolidWorks.Interop.swcommands.dll"
)
foreach ($dll in $requiredDlls) {
    $libDll = Join-Path $libDir $dll
    if (-not (Test-Path $libDll)) {
        throw "Gerekli Interop DLL eksik: $libDll. Once install.ps1 calistirin."
    }
}

Write-Host "Compiling SolidWorksMcpServer.exe..."
& $csc /nologo /target:exe /platform:x64 /optimize+ /codepage:65001 `
    /out:$outExe `
    /reference:"System.Web.Extensions.dll" `
    /reference:"System.Windows.Forms.dll" `
    /reference:"System.Drawing.dll" `
    /reference:"$libDir\SolidWorks.Interop.sldworks.dll" `
    /reference:"$libDir\SolidWorks.Interop.swconst.dll" `
    /reference:"$libDir\SolidWorks.Interop.swpublished.dll" `
    /reference:"$libDir\SolidWorks.Interop.swcommands.dll" `
    "$PSScriptRoot\src\Logger.cs" `
    "$PSScriptRoot\src\CadHudOverlay.cs" `
    "$PSScriptRoot\src\SolidWorksController.cs" `
    "$PSScriptRoot\src\McpServer.cs" `
    "$PSScriptRoot\src\Program.cs"

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

foreach ($dll in $requiredDlls) {
    $srcDll = Join-Path $libDir $dll
    $dstDll = Join-Path $binDir $dll
    if ((Test-Path $dstDll) -and ((Get-FileHash $srcDll -Algorithm SHA256).Hash -eq (Get-FileHash $dstDll -Algorithm SHA256).Hash)) {
        continue
    }
    Copy-Item $srcDll $dstDll -Force
}

Get-ChildItem "$binDir\*.old.exe" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue
}
Write-Host "Compilation succeeded: $outExe"
