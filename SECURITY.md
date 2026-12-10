# Security Policy

## Scope & Architecture

`SolidWorks-Agent` runs strictly locally on Windows over **MCP stdio (`stdin`/`stdout`)** and communicates with your local `SLDWORKS.exe` session via Windows COM Interop. It does not expose network ports, collect telemetry, or send CAD files to external servers.

### Built-in Safety Defaults
- `save_document` defaults to `overwrite: false` to prevent accidental overwriting of existing `.SLDPRT` / `.SLDASM` files.
- Proprietary `SolidWorks.Interop.*.dll` files are never bundled in the repository; `install.ps1` copies them only from your machine's local SOLIDWORKS installation.

## Reporting a Vulnerability

If you discover a security issue (such as unsafe path handling, command injection in installer scripts, or unintended file overwrite behavior):

1. Please **do not** open a public GitHub Issue with exploit details.
2. Report it privately via GitHub Security Advisories (**Security > Report a vulnerability** on this repository) or reach out via [mrhidir.com.tr](https://mrhidir.com.tr).
3. Include reproduction steps, affected script/file, and Windows/SOLIDWORKS version if applicable.
