🇬🇧 **English** | 🇹🇷 [Türkçe](README.tr.md)

# SolidWorks Autonomous CAD Agent (`solidworks-mcp` — `V1.0001`)

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?logo=windows&logoColor=white)](https://github.com/HoraciaHidir/SolidWorks-Agent)
[![Runtime](https://img.shields.io/badge/.NET%20Framework-4.8-512BD4?logo=dotnet&logoColor=white)](SolidWorksMcpServer.csproj)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-45-success)](#5-supported-45-mcp-tools-v10001)

A zero-dependency C# **Model Context Protocol (MCP) Server, CLI, and Agent Skill** that drives a real local **SOLIDWORKS** desktop session through official SolidWorks COM Interop (`SolidWorks.Interop.sldworks`) using natural language.

---

## 1. Architecture

```mermaid
flowchart LR
    Client["AI Client (Claude Desktop / Claude Code / Cursor / Antigravity)"] <-->|"JSON-RPC 2.0 (stdio)"| Server["SolidWorksMcpServer.exe (.NET 4.8)"]
    Server <-->|"COM Interop (ROT)"| SW["SOLIDWORKS Desktop (SLDWORKS.exe)"]
    Server --> HUD["Live CAD HUD Overlay"]
```

- **Zero External Dependencies:** Pure 64-bit C# compiled locally in ~2 seconds using Windows' built-in `.NET Framework 4.8` compiler (`csc.exe`) — no external SDK, paid bridge, or Python `win32com` required.
- **Clean & Legal Distribution:** Contains **no** prebuilt `.exe` or proprietary Dassault Systèmes `.dll` binaries. `install.ps1` detects your local SOLIDWORKS installation, copies the Interop DLLs from your machine's own `api\redist\` folder, and compiles against your exact SOLIDWORKS version.
- **Dual Execution Mode:**
  1. **MCP Stdio Server (`--mcp --v4`):** JSON-RPC 2.0 over stdio for Claude Desktop, Claude Code, Cursor, or Antigravity, with asynchronous `notifications/cancelled` cancellation, bounded timeouts, and a non-blocking **Live CAD HUD Overlay** showing real-time modeling progress.
  2. **Direct CLI (`--cli`, `--cli-file`, `--cli-b64`):** Invoke any of the 45 tools directly from PowerShell or automated test scripts (`--cli-file` and `--cli-b64` avoid Windows PowerShell JSON quoting issues).
- **Unit Safety:** All user-facing dimensions use **millimeters (`mm`)** and **degrees (`deg`)**; the server converts automatically to SolidWorks API **meters (`m`)** (`mm / 1000.0`).
- **Locale-Agnostic Plane Selection:** Works seamlessly with both English (`Front`, `Top`, `Right`) and Turkish (`Ön Düzlem`, `Üst Düzlem`, `Sağ Düzlem`) SOLIDWORKS installations.

---

## 2. Quick Start (Windows 10/11 x64)

### Prerequisites
- **Windows 10 / 11 (x64)**
- Local **SOLIDWORKS** desktop installation (with COM registration enabled)
- **.NET Framework 4.8** (pre-installed with Windows)
- Any MCP-compatible client (**Claude Desktop**, **Claude Code**, **Cursor**, or **Antigravity**)

### Method A — Download ZIP (Fastest)
1. Click **Code > Download ZIP** and extract the archive.
2. Double-click **`KURULUM.bat`**.

### Method B — Git Clone
```powershell
git clone https://github.com/HoraciaHidir/SolidWorks-Agent.git
cd SolidWorks-Agent
powershell -ExecutionPolicy Bypass -File .\install.ps1
```
*(Optional flags: `-UseCurrentFolder` to keep binaries in the cloned folder instead of `%LOCALAPPDATA%\SolidWorks-Agent`, or `-SolidWorksPath "D:\..."` for custom install directories.)*

### What `install.ps1` Does
1. Locates your local SOLIDWORKS folder (via Registry, COM ProgID, or common paths) and copies `SolidWorks.Interop.*.dll` locally.
2. Compiles `SolidWorksMcpServer.exe` tailored to your SOLIDWORKS version.
3. Installs the `solidworks-autonomous-cad` skill (`SKILL.md` + `standards.json`) under `%USERPROFILE%\.gemini\config\skills\solidworks-autonomous-cad\`.
4. Safely merges `solidworks-mcp` into `%USERPROFILE%\.gemini\config\mcp_config.json` without overwriting existing servers.
5. Verifies the binary using `SolidWorksMcpServer.exe --cli detect_solidworks`.

Once installed, restart your AI client, open SOLIDWORKS, and try:
> *"Create a new Part document in SOLIDWORKS, draw a 50 × 50 mm center rectangle on the Front Plane, extrude it 50 mm, inspect the feature tree dimensions, and save."*

---

## 3. Connecting to Any MCP Client

`install.ps1` places the compiled server at `%LOCALAPPDATA%\SolidWorks-Agent\bin\SolidWorksMcpServer.exe` (and auto-configures Antigravity). You can wire the exact same executable into any MCP client:

<details>
<summary><strong>Claude Desktop</strong> (<code>%APPDATA%\Claude\claude_desktop_config.json</code>)</summary>

```json
{
  "mcpServers": {
    "solidworks-mcp": {
      "command": "C:\\Users\\<YOUR_USERNAME>\\AppData\\Local\\SolidWorks-Agent\\bin\\SolidWorksMcpServer.exe",
      "args": ["--mcp", "--v4"]
    }
  }
}
```

</details>

<details>
<summary><strong>Claude Code</strong> (<code>claude mcp add</code> or project <code>.mcp.json</code>)</summary>

```powershell
claude mcp add solidworks-mcp -- "$env:LOCALAPPDATA\SolidWorks-Agent\bin\SolidWorksMcpServer.exe" --mcp --v4
```

</details>

<details>
<summary><strong>Cursor</strong> (<code>.cursor/mcp.json</code>)</summary>

```json
{
  "mcpServers": {
    "solidworks-mcp": {
      "command": "C:\\Users\\<YOUR_USERNAME>\\AppData\\Local\\SolidWorks-Agent\\bin\\SolidWorksMcpServer.exe",
      "args": ["--mcp", "--v4"]
    }
  }
}
```

</details>

---

## 4. Project Structure

```text
SolidWorks-Agent/
├── .agents/
│   ├── skills/solidworks-autonomous-cad/  # 45-tool CAD skill & DIN/ISO engineering standards
│   ├── plugins/solidworks-mcp/            # Workspace plugin manifest & agent rules
│   └── mcp_config.example.json            # Sample MCP configuration
├── .github/                               # Issue & PR templates
├── src/
│   ├── Program.cs                         # Entry point (MCP Stdio + CLI/--cli-file/--cli-b64 + HUD self-test)
│   ├── McpServer.cs                       # JSON-RPC 2.0 MCP server, async cancellation & 45 tool schemas
│   ├── SolidWorksController.cs            # SOLIDWORKS COM/API controller & B-Rep/CFD verifier
│   ├── CadHudOverlay.cs                   # Live floating CAD HUD status overlay
│   └── Logger.cs                          # File logger (logs/solidworks-mcp.log)
├── AGENTS.md                              # Workspace safety & unit rules
├── SolidWorksMcpServer.csproj             # .NET Framework 4.8 project file
├── build.ps1                              # One-command local compiler script
├── KURULUM.bat                            # One-click Windows setup launcher
├── install.ps1                            # Auto Interop extractor + builder + MCP installer
└── uninstall.ps1                          # Clean uninstaller
```

---

## 5. Supported 45 MCP Tools (`V1.0001`)

### Session & Core Part Modeling (1–15)
| Tool | Description |
| :--- | :--- |
| `detect_solidworks` | Detects a running SOLIDWORKS session via COM ROT or optionally launches it. |
| `get_active_document` | Reads the active document name, type (`Part`/`Assembly`/`Drawing`), and solid body summary. |
| `create_part_document` | Opens a new Part document configured with `MMGS` (`mm`, `g`, `s`) units. |
| `create_reference_plane` | Creates an offset or angled reference plane (`RefPlane`). |
| `create_sketch` | Creates a dimensioned and constrained 2D primitive sketch (`rectangle`, `center_rectangle`, `circle`). |
| `create_polygon_sketch` | Draws analytical polygons or tangent-arc profiles (cams, rotors, epitrochoids, etc.). |
| `extrude_sketch` | Converts a 2D sketch into a solid body (`Boss-Extrude`, with optional `feature_name` & `target_body_scope`). |
| `cut_extrude_sketch` | Cuts material from a solid body using a 2D sketch (`Cut-Extrude`). |
| `revolve_sketch` | Revolves a 2D profile around an axis (`Revolve`). |
| `loft_sections` | Lofts a solid body across two or more profile sketches (`Loft`). |
| `sweep_profile` | Sweeps a cross-section profile along a guide/path sketch (`Sweep`). |
| `pattern_feature` | Creates linear or circular patterns of an existing feature. |
| `add_fillet` | Applies fillets to specified edge coordinates or all sharp edges. |
| `add_chamfer` | Applies chamfers to specified edges. |
| `create_hex_bolt` | Generates an ISO-standard hex bolt with helical threads. |

### 3D Sketching, Surfacing, Multi-Body & Feature Tree Operations (16–29)
| Tool | Description |
| :--- | :--- |
| `create_world_polygon_sketch` | Creates analytical sketches in 3D world coordinates (`[x,y,z,r]`, circles, ellipses, lines, arcs, multi-loops). |
| `create_3d_line_sketch` | Creates a 3D sketch line between two 3D points (sweep paths or axes). |
| `create_plane_from_points` | Creates a perpendicular reference plane from an origin point and normal/target point. |
| `replace_sketch_polygon` | Replaces existing sketch entities with a 3D world analytical polygon (`[x,y,z,r]`). |
| `mirror_features` | Mirrors features or solid bodies across a reference plane (`InsertMirrorFeature2`). |
| `rename_feature` | Renames a feature in the FeatureManager tree. |
| `delete_feature` | Deletes named features from the FeatureManager tree. |
| `list_bodies` | Lists all solid and surface bodies in the active Part with volume/area/topology counts. |
| `combine_bodies` | Performs boolean solid operations (`subtract`, `add`, or `intersect`). |
| `fillet_edges_safe` | Applies range/angle-filtered fillets with fallback radii and a `max_seconds` time budget. |
| `split_line_project` | Projects a 2D sketch onto target faces via Split Line Projection with direction auto-verification. |
| `thicken_face_to_solid_body` | Offsets a selected face (`0 mm`) and thickens outward (`Merge=OFF`) into a separate solid body. |
| `extrude_face_convert_entities` | Opens a Convert Entities sketch on a planar SplitLine face and Boss-Extrudes scoped to a body (`ΔV > 0` check). |
| `delete_face_patch` | Deletes selected faces and patches adjacent faces flush (`DeleteFace -> Delete and Patch`). |

### B-Rep / CFD Inspection, Auditing, Appearance & Export (30–41)
| Tool | Description |
| :--- | :--- |
| `inspect_feature_tree` | Reports feature tree health, rebuild status, and `X/Y/Z` bounding-box verification (`force_rebuild: false` by default). |
| `inspect_cfd_geometry` | Audits B-Rep topology for CFD meshing (short edges, sliver faces, acute dihedral angles, Check3). |
| `inspect_faces` | Filters and lists B-Rep faces by area, surface type, feature name, normal vector, or bounding box. |
| `inspect_shell_profile` | Extracts sliced min/max cross-section bins along `x`/`y`/`z` and optional Loft section points. |
| `inspect_sketch` | Reads 2D/3D sketch line and arc segments in 3D world coordinates (`mm`). |
| `check_part_body_interference` | Runs Check3, `ClosestDistance`, and Parasolid overlap checks across all solid bodies in a Part. |
| `audit_cad_model` | Runs comprehensive B-Rep Check3, tree audit, body contact/overlap checks, optional SplitLine flatness, and STEP AP214 round-trip checks. |
| `capture_views` | Captures multi-angle PNG screenshots of the active model. |
| `hide_ref_geometry` | Hides all reference planes and sketches for clean 3D visualization. |
| `save_document` | Saves the active document (protected by `overwrite: false` by default). |
| `export_document` | Exports the active model to `.step` (AP214), `.stp`, `.x_t`, or `.stl`. |
| `set_feature_appearance` | Applies color, transparency, and material/glass appearance to features, bodies, or parts. |

### Assembly, Mating & Kinematics (42–45)
| Tool | Description |
| :--- | :--- |
| `create_assembly_and_add_components` | Creates a new Assembly or inserts part components into the active assembly. |
| `add_assembly_mate` | Adds `concentric`, `coincident`, `distance`, `angle`, or `gear` mates using topological face/plane selection. |
| `check_assembly_interference` | Verifies assembly interference volume (`mm³`) statically or across a `0–360°` angular sweep. |
| `animate_mechanism` | Drives an angle mate live to animate a mechanism and optionally export frames. |

---

## 6. CLI, Updating & Uninstalling

```powershell
# Re-extract Interop DLLs and rebuild after a SOLIDWORKS version upgrade:
powershell -ExecutionPolicy Bypass -File .\install.ps1 -RefreshInterop

# Standalone CLI smoke test (after install):
"$env:LOCALAPPDATA\SolidWorks-Agent\bin\SolidWorksMcpServer.exe" --cli detect_solidworks '{"connect_com":false,"start_if_not_running":false}'

# Uninstall Antigravity skill & MCP registration:
powershell -ExecutionPolicy Bypass -File .\uninstall.ps1
```

---

## 7. Contributing & Security

- Contributions are welcome! See [CONTRIBUTING.md](CONTRIBUTING.md) for local build/test instructions and PR guidelines.
- For local COM safety practices and vulnerability reporting, see [SECURITY.md](SECURITY.md).

## 8. License

Licensed under the [MIT License](LICENSE). SOLIDWORKS® and `SolidWorks.Interop.*.dll` are trademarks/property of Dassault Systèmes; they are not redistributed in this repository and are sourced locally from the user's own SOLIDWORKS installation during setup.

## 9. Author

**Ahmet Hıdır** — Mechanical Engineering Student · Automotive, HPDC & CAD Automation  
[Portfolio (`mrhidir.com.tr`)](https://mrhidir.com.tr) · [LinkedIn](https://www.linkedin.com/in/ahmet-hidir-1266a7262) · [GitHub (`@HoraciaHidir`)](https://github.com/HoraciaHidir)
