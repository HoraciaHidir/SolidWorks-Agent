@echo off
setlocal
chcp 65001 >nul
echo.
echo === SolidWorks Autonomous CAD Kurulumu Baslatiliyor ===
echo.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0install.ps1"
set EXIT_CODE=%ERRORLEVEL%
echo.
if %EXIT_CODE% NEQ 0 (
    echo [HATA] Kurulum sirasinda bir sorun olustu. Hata kodu: %EXIT_CODE%
) else (
    echo [TAMAM] Pencereyi kapatip Antigravity'yi yeniden baslatabilirsiniz.
)
pause
exit /b %EXIT_CODE%
