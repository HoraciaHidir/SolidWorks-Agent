# Contributing to SolidWorks-Agent

Thank you for helping improve **SolidWorks Autonomous CAD Agent**!

## Important Rules Before Opening a PR

1. **Never commit binaries or proprietary DLLs:** Do not commit `.exe` files, `bin/`, `lib/`, `logs/`, `output/`, or any `SolidWorks.Interop.*.dll` files. They belong to Dassault Systèmes and are always sourced locally by `install.ps1`.
2. **Preserve unit conventions:** All external MCP tool parameters must accept **millimeters (`mm`)** and **degrees (`deg`)**, converting internally to SolidWorks API meters (`mm / 1000.0`) or radians.
3. **Keep `.NET Framework 4.8` compatibility:** Code in `src/` compiles via `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe` (`build.ps1`) with zero NuGet packages. Avoid C# 8+ syntax features not supported by the built-in .NET 4.8 compiler.
4. **Locale independence:** Plane and feature selectors should support both English (`Front`, `Top`, `Right`) and Turkish (`Ön Düzlem`, `Üst Düzlem`, `Sağ Düzlem`) SOLIDWORKS sessions without breaking localized installs.

## Local Build & Verification

```powershell
# Refresh Interop DLLs and compile locally in the repo folder
powershell -ExecutionPolicy Bypass -File .\install.ps1 -UseCurrentFolder -SkipCliTest

# Test CLI dispatch without requiring a running SolidWorks window
.\bin\SolidWorksMcpServer.exe --cli detect_solidworks '{"connect_com":false,"start_if_not_running":false}'

# Test the live CAD HUD overlay
.\bin\SolidWorksMcpServer.exe --hud-test 2

# Validate PowerShell syntax and JSON configs before pushing
Get-ChildItem -Filter *.ps1 | ForEach-Object {
    $errors = $null
    [System.Management.Automation.Language.Parser]::ParseFile($_.FullName, [ref]$null, [ref]$errors) | Out-Null
    if ($errors.Count -gt 0) { throw "Syntax error in $($_.Name)" }
}
```

## Pull Request Process

1. Fork the repository and create a feature branch from `main`.
2. Update `src/McpServer.cs` schemas and `.agents/skills/solidworks-autonomous-cad/SKILL.md` if adding or changing tool parameters.
3. Update both `README.md` and `README.tr.md` if user-facing behavior changes.
