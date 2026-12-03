<!-- sovereign-studio:hero:start -->
<p align="center">
  <img src="docs/assets/hero-banner.png" alt="DeskLux — OPTICAL LUMINANCE SYNC" width="100%" />
</p>
<!-- sovereign-studio:hero:end -->

# DeskLux — 3-Display Nits Brightness Sync & Display-Off Suite (v1.3.0)

[![Release](https://img.shields.io/github/v/release/mischa-thisness/desklux?style=flat-square)](https://github.com/mischa-thisness/desklux/releases)
[![CI](https://github.com/mischa-thisness/desklux/actions/workflows/ci.yml/badge.svg)](https://github.com/mischa-thisness/desklux/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg?style=flat-square)](LICENSE)
[![Platforms](https://img.shields.io/badge/Platforms-macOS%20%7C%20Windows%2011%20%7C%20Linux%20MCP-222222?style=flat-square)](#quick-start)
[![MCP](https://img.shields.io/badge/MCP-Streamable%20HTTP%20%26%20Stdio-6E56CF?style=flat-square)](#ai-agent--mcp-integration)
[![Zero Cloud](https://img.shields.io/badge/Cloud-Zero%20Cloud%20Local%20Mesh-16A34A?style=flat-square)](#security-model)

Zero-cloud, nits-calibrated multi-display brightness controller, visual **Calibration Patch Studio**, race-free keep-awake **Display-Off** pipeline, and **native embedded MCP / REST / OpenAPI 3.1 / SSE AI-agent server** with full feature parity across **macOS** (`DeskLux.app`) and **Windows 11** (`DeskLuxWin.exe`).

[Highlights](#highlights) · [AI Agent & MCP](#ai-agent--mcp-integration) · [Parity Matrix](#windows--macos-feature-parity-matrix-v130) · [Repository Layout](#repository-layout) · [Quick Start](#quick-start) · [Configuration](#configuration-configdesk-brightnessconfigjson) · [Security Model](#security-model) · [Documentation](#documentation)

Licensed under the [MIT License](LICENSE).

---

<!-- sovereign-studio:showcase:start -->
## Visual Showcase

<p align="center">
  <img src="docs/assets/showcase-desktop.png" alt="DeskLux Visual Showcase" width="100%" />
</p>
<!-- sovereign-studio:showcase:end -->

---

## Highlights

- **AI-Native / Full MCP Controllability (Zero Dependencies):**
  - **Embedded Streamable HTTP MCP (`http://127.0.0.1:18432/mcp`):** Built directly into both `DeskLux.app` (Swift POSIX loopback server) and `DeskLuxWin.exe` (C# .NET 10 TCP server) — connect Antigravity, Claude Code, Cursor, Codex, VS Code, Windsurf, or OpenAI Agents with zero Python/Node runtime required.
  - **Universal Stdio & Standalone HTTP MCP:** Zero-dependency Python 3.9+ stdlib server (`mcp/desklux_mcp.py`, macOS/Windows/Linux, fast-path live proxy + full standalone fallback + `--http` mode + isolated `--self-test`) plus native zero-Python `DeskLuxWin.exe --mcp` on Windows.
  - **10 Intent-Shaped Read & Write Tools + 4 Live Resources + 3 Prompts:** Full control over calibrated nits/percent luminance, smooth brightness ramps, 1-call lighting presets (`darkroom`, `night_oled`, `evening`, `studio`, `match`, `daylight`, `max`, custom), keep-awake display power (`displays_off_awake`, `displays_wake`, `desk_off`), calibration curves & trims, peer workstation routes, cross-peer sync, circadian schedules, configuration, and hardware diagnostics.
  - **Local REST API v1 + OpenAPI 3.1 + Live SSE Events:** `/api/v1/*`, `/openapi.json`, `/.well-known/agent.json`, and `/api/v1/events` real-time SSE stream, plus repo-root [llms.txt](llms.txt), [AGENTS.md](AGENTS.md), and portable [skills/desklux/SKILL.md](skills/desklux/SKILL.md).
  - **Built-In Safety Guardrails:** Loopback-only (`127.0.0.1:18432`) by default, browser `Origin:` CSRF rejection (`403`), `Cache-Control: no-store`, optional constant-time Bearer token (`agentRemoteToken`), master kill switch (`agentMcpEnabled`), automatic secret redaction, configurable luminance ceiling/floor (`agentMinNits` / `agentMaxNits`), and opt-in workstation lock gate (`agentAllowLock`, default `false`).

- **Perceptually Matched Nits Synchronization Across 3 Heterogeneous Panels:**
  1. **External OLED Monitor (e.g. ASUS ROG Swift PG32UCDP):** Uses Win32 `DisplayConfigSetDeviceInfo(0xFFFFFFEE)` `SDRWhiteLevel` when Windows HDR is ON (working around monitor HDR DDC/CI locks), GDI-matched `dxva2` DDC/CI `VCP 0x10` when HDR is OFF, or direct POSIX loopback HTTP (`127.0.0.1:55777`) to BetterDisplay Pro when KVM-switched to macOS.
  2. **MacBook Pro Liquid Retina XDR:** Controls true luminance (`brightnessNits`) via BetterDisplay Pro local HTTP API (`127.0.0.1:55777`) using raw POSIX sockets (avoiding macOS `NSURLSession` NECP policy log spam), with live **Follow Keys** polling + echo suppression.
  3. **Windows Internal OLED Laptop Panel (e.g. Lenovo Legion Pro 7 `SDC420B`):** Controls backlight via WMI `WmiSetBrightness` using a calibrated piecewise nits-to-WMI curve + live `WmiMonitorBrightnessEvent` (**Follow Fn**) watcher with cross-process echo suppression.

- **Visual Calibration Patch Studio & Symmetrical Config Sync:**
  - Built-in synchronized reference test patterns (`1`–`4`: Mid Gray, White Card, Split Step, Checker) with live trim adjustment and 1-click anchor saving pushed across both workstations.
  - Symmetrical `peers` configuration lets `DeskLux.app` and `DeskLuxWin.exe` use the same `~/.config/desk-brightness/config.json` layout. **Push Config** (`sync-config`, `desklux_sync push_config`, `desklux_calibration push_to_peer`, Save Anchor + Sync) sends only the calibration (`displays`, `presets`, `nitsSteps`) over the private peer mesh (`:8443`); the peer merges those keys into its own file and keeps everything else (tokens, `agent*` guardrails, `peers`, Sonos, port, Follow Keys, `targetNits`). A peer whose `config.json` cannot be read is left untouched and the push reports failure.

- **Race-Free Display-Off (Keep Awake) & Full Desk-Off:**
  - Native Objective-C (`display-off-kbd`) and C# (`display-off.exe`) helpers turn monitors off cleanly while keeping background tasks, SSH, and media pipelines running, with instant keyboard wake and optional Sonos mute via `~/.config/sonos-beam/config.json`.

---

## AI Agent & MCP Integration

Whenever `DeskLux.app` or `DeskLuxWin.exe` is running (or via `python3 mcp/desklux_mcp.py --http`), your entire multi-monitor desk is immediately controllable by any AI agent over **Streamable HTTP MCP**, **stdio MCP**, or **REST + SSE**.

### 1-Step MCP Connection

**Option A — Embedded Streamable HTTP MCP (Recommended · Zero Dependencies):**
Works with Antigravity, Cursor, Claude Code, Codex, Windsurf, and OpenAI Agents. Every HTTP request, loopback included, must carry the API token, so generate the snippet instead of typing it (it contains your token; keep it out of shared files):
```bash
python3 mcp/desklux_mcp.py --print-config http     # or: DeskLuxWin.exe --mcp-config http / DeskLux mcp-config http
```
```json
{
  "mcpServers": {
    "desklux": {
      "url": "http://127.0.0.1:18432/mcp",
      "headers": { "Authorization": "Bearer <agentRemoteToken from config.json>" }
    }
  }
}
```
For **VS Code** (`.vscode/mcp.json`), use `--print-config vscode`, which emits `"servers": { "desklux": { "type": "http", "url": "http://127.0.0.1:18432/mcp", "headers": { ... } } }`. The app generates the token on first start (or the generator does, on first use) and stores it as `agentRemoteToken`; the stdio servers in Option B read it from `config.json` themselves and need no header.

**Option B — Stdio MCP (Claude Desktop / Offline Fallback / Zero-Python Windows):**
- **Cross-platform Python 3.9+ stdlib** (proxies live `:18432/mcp`, falls back cleanly to local CLI / BetterDisplay / config when the GUI app is closed):
  ```json
  { "mcpServers": { "desklux": { "command": "python3", "args": ["/path/to/desklux/mcp/desklux_mcp.py"] } } }
  ```
- **Windows native (zero Python):**
  ```json
  { "mcpServers": { "desklux": { "command": "C:\\path\\to\\DeskLuxWin.exe", "args": ["--mcp"] } } }
  ```
- **CLI Config Generators:** Run `python3 mcp/desklux_mcp.py --print-config [http|stdio|claude|cursor|antigravity|codex|vscode]`, `DeskLuxWin.exe --mcp-config`, or `DeskLux mcp-config`.

### MCP Tools, Resources & Prompts

| Tool | Read-Only | Controls |
|---|---|---|
| `desklux_status` | Yes | Live luminance (nits & %), HDR/DDC/WMI/BetterDisplay health, power state, peer RTT, sync mode, schedule, guardrails |
| `desklux_brightness` | No | `get`, `set_nits`, `set_percent`, `step`, smooth `ramp`, or `match_all` (`all`/`local`/`peer`/`swift`/`retina`/`legion`) |
| `desklux_preset` | No | 1-call presets (`darkroom`, `night_oled`, `evening`, `studio`, `match`, `daylight`, `max`, `custom`) + `list`/`save`/`delete` |
| `desklux_display_power` | No | `status`, `displays_off_awake`, `displays_wake`, `desk_off` (optional Sonos mute, opt-in workstation lock, `dry_run`) |
| `desklux_calibration` | No | `get`, `upsert_anchor`, `set_curve`, `set_trim`, `reset`, `push_to_peer` for per-display curves & trims |
| `desklux_peers` | No | `list`, live `ping` (RTT, configured and trusted peers only), `upsert`, or `remove` peer workstations & mesh routes |
| `desklux_sync` | No | `trigger_sync`, `enable_auto_sync`, `disable_auto_sync`, `set_primary_source`, `push_config` |
| `desklux_schedule` | No | `get`, `set`, `enable`, `disable`, `apply_now`, `clear` circadian / time-of-day brightness schedules |
| `desklux_config` | No | `get` (tokens redacted) or `set` whitelisted preferences (agent guardrails are read-only) |
| `desklux_diagnostics` | Yes | Non-destructive verification of CCD/HDR, DDC/CI, WMI, BetterDisplay loopback, peer reachability, power helpers, config |

- **4 Live Resources (`resources/read`):** `desklux://status`, `desklux://displays`, `desklux://calibration`, `desklux://config` *(secret tokens automatically redacted)*.
- **3 Built-In Prompts (`prompts/get`):** `match-desk-lighting`, `oled-night-mode`, `calibrate-displays`.

### What Your AI Agent Can Do (Example Prompts)

- **Diagnose display backends & peer mesh RTT (Read):** *"Check current nits across all three monitors, verify HDR SDRWhiteLevel / DDC/CI / WMI / BetterDisplay health, and ping my peer workstation."* → calls `desklux_status`, `desklux_diagnostics`, and `desklux_peers(action="ping")`.
- **Smoothly dim every panel for OLED night work (Write):** *"Ramp all connected displays smoothly down to 85 nits over 600 ms and apply the `night_oled` preset."* → calls `desklux_brightness(action="ramp", nits=85, duration_ms=600, steps=6)` and `desklux_preset(action="apply", preset="night_oled")`.
- **Tune calibration trims & sync across machines (Write):** *"Trim the laptop OLED by `+6` nits, save a new calibration anchor, and push the updated config to my peer Mac/PC."* → calls `desklux_calibration(action="set_trim", ...)` and `desklux_sync(action="push_config")`.
- **Automate circadian lighting schedules (Write):** *"Set up a daily schedule that switches to `studio` at 09:00, `evening` at 19:00, and `night_oled` at 22:30."* → calls `desklux_schedule(action="set", ...)`.
- **Keep-awake Desk-Off with safety bounds (Write + Guardrail):** *"Turn all monitors off while keeping background builds running and mute Sonos"* → calls `desklux_display_power(action="desk_off", mute_sonos=true)` (clamping luminance writes to `agentMinNits`..`agentMaxNits` and refusing workstation lock unless `agentAllowLock: true`).

### Local REST API v1, OpenAPI 3.1 & Real-Time SSE

All tools are also exposed as standard JSON HTTP endpoints on `http://127.0.0.1:18432`:
- **Discovery & Live Stream:** `GET /.well-known/agent.json`, `GET /openapi.json` (OpenAPI 3.1.0), `GET /api/v1/status`, `GET /api/v1/displays`, `GET /api/v1/calibration`, `GET /api/v1/config`, `GET /api/v1/diagnostics`, `GET /api/v1/events` (`text/event-stream` SSE), and `GET /api/v1/server-proof?nonce=<hex>` (no token; lets a client check the server holds the token before sending it, see [SECURITY.md](SECURITY.md)).
- **Control (`POST`):** `/api/v1/brightness`, `/api/v1/preset`, `/api/v1/power`, `/api/v1/calibration`, `/api/v1/peers`, `/api/v1/sync`, `/api/v1/schedule`, `/api/v1/config`, and `/api/v1/tool/<tool_name>`.

```bash
# The API token (agentRemoteToken in config.json) is required on every request
DESKLUX_TOKEN=$(python3 -c "import json,os;print(json.load(open(os.path.expanduser('~/.config/desk-brightness/config.json')))['agentRemoteToken'])")

# Inspect unified 3-display state
curl -s -H "Authorization: Bearer $DESKLUX_TOKEN" http://127.0.0.1:18432/api/v1/status

# Smoothly ramp all displays to OLED night lighting
curl -s -X POST http://127.0.0.1:18432/api/v1/brightness \
  -H "Authorization: Bearer $DESKLUX_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"action":"ramp","nits":90,"duration_ms":600,"steps":6}'

# Subscribe to real-time luminance & sync events (SSE)
curl -N -H "Authorization: Bearer $DESKLUX_TOKEN" http://127.0.0.1:18432/api/v1/events
```

See [mcp/README.md](mcp/README.md) for complete schemas, remote Bearer token auth, and isolated self-test instructions (`python3 mcp/desklux_mcp.py --self-test`).

---

## Windows ↔ macOS Feature Parity Matrix (v1.3.0)

| Feature | macOS (`DeskLux.app`) | Windows (`DeskLuxWin.exe`) |
|---|---|---|
| **Embedded AI Agent / MCP Server** | `http://127.0.0.1:18432/mcp` + REST + OpenAPI 3.1 + SSE | `http://127.0.0.1:18432/mcp` + REST + OpenAPI 3.1 + SSE + `--mcp` stdio |
| **Toggle Control Center** | `Ctrl + Opt + Cmd + D` / Menu Bar / `--toggle` | `Ctrl + Alt + D` / Tray Icon / `--toggle` |
| **Step Brightness (All 3)** | `Ctrl + Opt + Cmd + - / =` (Hammerspoon → native CLI) | `Ctrl + Alt + - / =` (Win32 global hotkey) |
| **Match All to Local Display** | `Ctrl + Opt + Cmd + L` / `Match Local` / `sync` | `Ctrl + Alt + L` / `Match Local` / `sync` |
| **Follow Laptop Keys** | `Follow Keys` toggle (BetterDisplay Retina poll + echo guard) | `Follow Fn` toggle (WMI event watcher + cross-process echo guard) |
| **KVM / Hot-Plug Auto-Refresh** | `NSApplication.didChangeScreenParametersNotification` | `SystemEvents.DisplaySettingsChanged` (debounced) |
| **Dynamic Presets & Cap Swift** | 6 presets + `Cap Swift` toggle (`15–500` or `15–265` nits) | 6 presets + `Cap Swift` toggle (`15–500` or `15–265` nits) |
| **Calibration Patch Studio** | 4 patterns (`1`–`4`), `F` full/windowed, `-`/`=` step, cross-mesh patch sync | 4 patterns (`1`–`4`), `F` full/windowed, `-`/`=` step, cross-mesh patch sync |
| **Headless CLI & Native OSD** | `status`, `set` (`--raw`), `step`, `preset`, `sync`, `calibrate`, `calibrate-ui`, `patch`, `sync-config`, `displays-off`, `wake`, `mcp-config` + `--osd` | `status`, `set` (`--raw`), `step`, `preset`, `sync`, `calibrate`, `calibrate-ui`, `patch`, `sync-config`, `displays-off`, `wake`, `--mcp`, `--mcp-config` + `--osd` |
| **Displays Off (Keep Awake) & Desk Off** | `display-off-kbd` + `desk-off` (⌃⌥⌘0 / Panel / Raycast) | `display-off.exe` + `desk-off.py` (Panel / Raycast) |
| **Raycast Script Commands** | 9 scripts (`macos/raycast/`) | 9 scripts (`windows/raycast/`) |

---

<!-- sovereign-studio:arch:start -->
## Architecture & Signal Flow

<p align="center">
  <img src="docs/assets/architecture.png" alt="DeskLux Architecture & Signal Flow" width="100%" />
</p>
<!-- sovereign-studio:arch:end -->

---

## Repository Layout

```text
desklux/
├── macos/
│   ├── DeskLux/              # Native SwiftUI/AppKit arm64 menu bar app, CLI & embedded MCP (v1.3.0)
│   ├── cli/                  # desk-brightness (native-delegating) & desk-off CLIs
│   ├── display-off-kbd/      # Native Objective-C keyboard-wake display-off helper (main.m)
│   ├── hammerspoon/          # Desk Off (⌃⌥⌘0) & DeskLux (⌃⌥⌘ - / = / L) Lua bindings
│   ├── launchagents/         # us.thisness.desklux.plist LaunchAgent template
│   ├── raycast/              # 9 macOS Raycast Script Commands
│   └── install.sh            # Build + install: helpers in DeskLux.app, ~/.local/bin links, LaunchAgent
├── windows/
│   ├── DeskLuxWin/           # Native .NET 10 WPF tray app, CLI, --mcp stdio & embedded MCP (v1.3.0)
│   ├── DeskLuxWin.Tests/     # xUnit tests (curve vectors, CLI/argv contracts, config, REST router)
│   ├── display-off/          # Native C# Windows display-off helper (DisplayOff.cs -> display-off.exe)
│   ├── bin/                  # desk-brightness.cmd, desk-off.cmd, desk-off.py
│   ├── raycast/              # 9 Windows Raycast Script Commands
│   ├── build.ps1             # Publish app + helpers to DeskLuxWin/publish (-BuildDisplayOff, -RestartTray, -ExportIcon)
│   └── install.ps1           # Build + install to %LOCALAPPDATA%\Programs\DeskLux, logon task, start
├── mcp/
│   ├── desklux_mcp.py        # Universal zero-dependency Python 3.9+ stdlib stdio & --http MCP server
│   └── README.md             # MCP client configs, REST/SSE examples & safety guardrails
├── skills/
│   └── desklux/SKILL.md      # Portable cross-agent skill definition
├── config/
│   ├── config.schema.json    # JSON Schema: single definition of config.json (keys, types, defaults)
│   ├── validate_config.py    # Stdlib validator used by CI (example + every program's defaults)
│   └── config.example.json   # Example ~/.config/desk-brightness/config.json
├── spec/
│   ├── golden/               # curve_vectors.json: expected curve math for every implementation
│   └── contracts/            # desk-off-argv.json: command lines the apps pass to desk-off
├── tests/                    # pytest suite (vectors, argv contracts, MCP core); hermetic, no hardware
├── scripts/hygiene_check.py  # Zero-PII hygiene gate (paths, private IPs, emails, tokens); run locally and in CI
├── .github/workflows/ci.yml  # CI: .NET 10 build + xUnit, pytest on 3 OSes x 3 Pythons, Swift compile, display-off-kbd self-test & hygiene gate
├── .github/workflows/codeql.yml # CodeQL for C#, Swift, Python and the workflows
├── llms.txt                  # Machine-readable AI discovery index
├── AGENTS.md                 # Developer / coding-agent quick context
├── SECURITY.md               # Security architecture & vulnerability disclosure policy
├── CONTRIBUTING.md           # Build, parity & PR guidelines
└── LICENSE                   # MIT License
```

---

## Quick Start

### 1. Prerequisites

| Platform | Required | Optional (for extra features) |
|---|---|---|
| **macOS** | macOS 14+ (Apple Silicon), Xcode Command Line Tools (`swiftc`), [BetterDisplay Pro](https://github.com/waydabber/BetterDisplay) with Local HTTP server enabled on `:55777` | Hammerspoon (global hotkeys), Raycast, Python 3.9+, Tailscale peer mesh (`:8443`) |
| **Windows 11** | Windows 11 (x64), [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (or .NET 10 SDK to build from source; pinned by `windows/global.json`) | Raycast, Python 3.9+ (for `desk-off.py` / `mcp/desklux_mcp.py`), Tailscale peer mesh (`:8443`) |
| **Linux / Headless** | Python 3.9+ | Runs `mcp/desklux_mcp.py` in stdio or `--http` mode |

### 2. Build & Run

#### Windows 11
```powershell
git clone https://github.com/mischa-thisness/desklux.git
cd desklux\windows
.\install.ps1            # add -AddToPath to use desk-brightness / desk-off from any shell
```
`install.ps1` builds the app (`build.ps1 -BuildDisplayOff`), copies it and its helpers to `%LOCALAPPDATA%\Programs\DeskLux`, registers the `\DeskLuxWin-Tray` logon task for the current user with least privilege (`RunLevel Limited`, never elevated), starts the tray app and prints what it installed. Run it from a normal (not elevated) prompt; run it again after pulling to update, or with `-Uninstall` to remove the app, task and PATH entry. `-NoAutostart`, `-NoStart` and `-SkipBuild` skip those steps.

| Installed to `%LOCALAPPDATA%\Programs\DeskLux` | Used by |
|---|---|
| `DeskLuxWin.exe` | tray app, CLI, MCP; the Mac peer runs it from here |
| `display-off.exe` | display power (the app calls it directly for local-only display off/wake) |
| `desk-off.py`, `desk-off.cmd` | display power across both machines and Sonos mute (needs Python 3.9+ from python.org) |
| `desk-brightness.cmd` | `DeskLuxWin.exe` shim for shells and scripts |

The app looks for its helpers in its own folder, so moving or cleaning the git checkout does not affect the installed copy. Helpers hand-copied to `~\.local\bin` by older setups are only used when the installed copy is missing; `install.ps1` lists them so they can be deleted. For development, `.\build.ps1 -BuildDisplayOff` publishes the same layout to `windows\DeskLuxWin\publish`, and `dotnet build windows\DeskLuxWin\DeskLuxWin.csproj -c Release` only compiles. The app targets .NET 10 (LTS) and is published framework-dependent, so an install made with the earlier .NET 8 build needs the .NET 10 Desktop Runtime before `install.ps1` is run again; the .NET 8 runtime can be removed afterwards.

#### macOS
```bash
git clone https://github.com/mischa-thisness/desklux.git
cd desklux/macos
./install.sh
```
`install.sh` builds `/Applications/DeskLux.app` (`DeskLux/build.sh --with-display-off`), which carries its helpers (`Contents/Resources/bin/desk-off` and `desk-brightness`, signed `Contents/Helpers/display-off-kbd`), links them from `~/.local/bin` for Raycast, Hammerspoon, your shell and the Windows peer, installs and loads the LaunchAgent `us.thisness.desklux` so the app starts at login, and prints what it installed. Options: `--no-autostart`, `--no-build`, `--bin-dir DIR`, `--uninstall` (removes the links and the LaunchAgent). An older hand-copied helper in `~/.local/bin` is kept as `<name>.pre-install`. Allow Accessibility and Input Monitoring when macOS asks, and add `~/.local/bin` to `PATH` if the script says it is missing.

BetterDisplay must show the Mac displays under the names in `displays.<name>.macName` (defaults `Retina` for the built-in panel and `Swift` for the external monitor); rename them in BetterDisplay or change `macName` in `config.json`.

#### Two machines (peer sync, cross-machine display power)
Run the install script on both machines, then list both in `peers` (see [Configuration](#configuration-configdesk-brightnessconfigjson)). Machines reach each other through a Tailscale peer-mesh service on `:8443` that runs commands for a bearer token (`~/.config/antigravity-mesh/token`); it is not part of this repository. The Mac runs `%LOCALAPPDATA%\Programs\DeskLux\DeskLuxWin.exe` and `display-off.exe` on the PC, and the PC runs `desk-off` from `DeskLux.app` (or `~/.local/bin`) on the Mac, so both machines need the installed layout above. Without the mesh each machine works on its own. The mesh token lets its holder run any command on the other machine; DeskLux builds every peer command from allowlisted, quoted values, but read [SECURITY.md](SECURITY.md) (Peer Mesh Dependency and Trust Model) before setting it up.

#### Universal Python MCP Server (Any OS)
```bash
# Run isolated self-test (zero mutation to your real config)
python3 mcp/desklux_mcp.py --self-test

# Start standalone loopback HTTP + REST + OpenAPI + SSE server
python3 mcp/desklux_mcp.py --http --port 18432
```

---

## Configuration (`~/.config/desk-brightness/config.json`)

Copy [config/config.example.json](config/config.example.json) to `~/.config/desk-brightness/config.json` (or override the path with `DESKLUX_CONFIG_PATH`). Every key, its type and its default are defined once in [config/config.schema.json](config/config.schema.json); check a hand-edited file with `python3 config/validate_config.py ~/.config/desk-brightness/config.json`. Keys a program does not know are kept when it saves, so a newer build's settings survive an older build. `version` is the schema version: loaders upgrade older files when they read them and keep (but warn about) a newer one.

1. **Symmetrical Peer Workstations (`peers`):** Both macOS and Windows read the same `peers` array and automatically pick their own OS entry as local and the opposite OS entry as peer:
   ```json
   {
     "peers": [
       { "name": "studio-mac", "os": "macos",   "url": "https://studio-mac.example.ts.net:8443", "tailscaleIp": "100.64.0.10", "enabled": true },
       { "name": "desk-pc",    "os": "windows", "url": "https://desk-pc.example.ts.net:8443",    "tailscaleIp": "100.64.0.20", "enabled": true }
     ]
   }
   ```
   Peer endpoints can also be auto-discovered from `~/.config/antigravity-mesh/peers.json` or overridden via `DESKLUX_PEER_URL`, `DESKLUX_PEER_NAME`, and `DESKLUX_LOCAL_NAME`.

   Peer URLs must be `https://`. The mesh token is only sent to origins listed in the mesh's `peers.json`, in `DESKLUX_PEER_URL` / `DESKLUX_MESH_TRUSTED_ORIGINS`, or in `~/.config/antigravity-mesh/desklux-trusted-origins.txt` (one `https://host:port` per line). If your peer URL lives only in DeskLux's `config.json`, add its origin to that file once on each machine, otherwise sync reports "Peer URL origin is not trusted for the mesh token". Details in [SECURITY.md](SECURITY.md).
2. **Optional Sonos Mute on Desk-Off (`sonosIp`):** `desk-off` automatically resolves your Sonos speaker IP from `sonosIp` in `config.json`, `DESKLUX_SONOS_IP`, or `~/.config/sonos-beam/config.json`. The value must be an IPv4 address on your LAN (10/8, 172.16/12, 192.168/16 or 169.254/16), for example `192.168.0.50`; a hostname such as `sonos.local` is skipped with `sonos_ip_invalid`, so give the speaker a DHCP reservation and use its address.
3. **AI Agent & MCP Guardrails:**
   - `"agentMcpEnabled"` (default `true`): Master kill switch for `/mcp`, `/api/v1/*` and the stdio MCP servers' standalone mode. If `config.json` cannot be read and the process has no earlier good copy, agent control is treated as disabled until the file is fixed.
   - `"agentMcpPort"` (default `18432`, env `DESKLUX_MCP_PORT`): Loopback HTTP port.
   - `"agentMinNits"` / `"agentMaxNits"` (defaults `15` / `450`): Luminance bounds enforced on autonomous agent writes. `"force": true` is honoured only when `"agentAllowForce"` (default `false`) is `true`, which also lets agents change calibration curves by more than the small-step limit.
   - `"agentAllowDisplayPower"` (default `true`) & `"agentAllowLock"` (default `false`): Explicit gates for display sleep/wake and workstation locking, applied to `dry_run` calls too. Locking is Windows-only: macOS refuses `lock` with `lock_unsupported_on_macos`, and Windows results report per host that the macOS peer was not locked.
   - Every `agent*` setting is read-only through the agent API: `desklux_config set` refuses them with `guardrail_not_agent_settable`. Change them by editing this file.
   - `"agentTokens"` (default `[]`): Extra named API tokens with limited rights, each `{"label": "home-assistant", "token": "<32+ random characters>", "scopes": ["brightness"]}`. Scopes are `read`, `brightness` (brightness, presets, schedule, sync), `power` (display power) and `admin` (everything, including peers, calibration, config and config push); every token may read. `agentRemoteToken` stays the owner token with full rights. Entries with an invalid or reserved label (`default`, `stdio`, `loopback`), a token shorter than 32 characters or an unknown scope are ignored. A call outside the token's scopes gets `400 insufficient_scope`. See [Agent access control](#agent-access-control).
   - `"agentConfirmSensitive"` (default `true`): Peer changes (`desklux_peers upsert`/`remove`), `desklux_sync push_config`, `desklux_calibration push_to_peer` and Windows workstation lock wait for a click in the tray / menu-bar app and are refused after 30 seconds without one (`confirmation_timeout`). Without the app (`desklux_mcp.py`, `DeskLuxWin.exe --mcp` standalone) they are refused with `confirmation_unavailable`; set this to `false` to allow them there without confirmation.
   - `"agentShowNetworkDetails"` (default `false`): Show peer URLs, tailnet names and LAN / tailnet IP addresses to agents. With `false` they are replaced with `<redacted>` in all agent output; peers stay usable by name (`desklux_peers ping`, `remove`). Set it to `true` only if your MCP client runs locally or you accept that these details reach its provider.
   - `"agentRemoteToken"` (default `""`, env `DESKLUX_MCP_TOKEN`): API token every caller must send as `Authorization: Bearer <token>` (or `X-DeskLux-Token`). When it is empty, `DeskLux.app`, `DeskLuxWin.exe` and `desklux_mcp.py --http` generate a random 43-character token on first start and save it here; the stdio MCP servers and `--print-config` / `--mcp-config` read it from this file. To rotate it, clear the value (or set a new one) and re-run the client config generator.
   - `"agentRequireAuth"` (default `true`, env `DESKLUX_REQUIRE_TOKEN=1/0`): Require the token from loopback callers too. Setting it to `false` restores the old unauthenticated loopback access (any local process, other user account, container or port forward can then drive the API); remote callers always need the token.
   - `"agentAllowRemote"` (default `false`) & `"agentBindAddress"` (default `""`): Listen beyond loopback for Tailscale/LAN agents. Remote mode only starts with an explicit IP-literal bind address (for example this machine's Tailscale `100.x` address; `"0.0.0.0"` for every interface must be chosen on purpose) and a token of at least 32 characters; otherwise the server stays on `127.0.0.1`. Traffic is plain HTTP, so prefer `tailscale serve` (TLS) in front of the loopback listener; see [SECURITY.md](SECURITY.md). Upgrading: `agentAllowRemote: true` without `agentBindAddress` used to listen on every interface and now stays on loopback until you set the address.
4. **If `config.json` cannot be read (typo, trailing comma, wrong value type):** no DeskLux program overwrites it. Defaults are only written when the file does not exist. The unreadable file stays in place and is copied once to `config.json.corrupt-<timestamp>`; the running app keeps the last settings it loaded successfully, refuses to save, and reports the problem in its status line, on the CLI's stderr, and in `desklux_diagnostics` (`config.valid: false`, `config.error`, `config.corrupt_copy`). Fix the file and it is picked up again. Every successful save also keeps the previous file as `config.json.bak`.

---

## Security Model

- **Zero Cloud:** All display DDC/CI, Win32 CCD, WMI, BetterDisplay HTTP, peer mesh, and MCP/REST/SSE traffic remains strictly local or on your private Tailscale mesh. DeskLux itself never contacts a cloud service, but an MCP client backed by a hosted model sends the tool results it receives to that model's provider. Network identifiers are hidden from agents by default: peer URLs, tailnet names and LAN or tailnet IP addresses become `<redacted>` in every tool result, resource, REST response and SSE event, because the MCP client may be a hosted model that sends tool results to its provider. Loopback addresses, peer names and `localName` stay visible (choose names that do not identify you). `"agentShowNetworkDetails": true` in `config.json` turns this off; like every `agent*` key it cannot be changed through the agent API.
- **Local Logs:** `desk-off` logs one line per run with the outcome of each step (no peer names, addresses, Sonos room or remote output unless `DESKLUX_LOG_VERBOSE=1`) and moves the log to `desk-off.log.1` at 256 KB; `display-off-kbd` leaves device names and USB IDs out of its log unless `--log-devices` or `DESKLUX_LOG_VERBOSE=1` is given.
- **Browser CSRF / DNS-Rebinding Defense:** All HTTP control endpoints reject requests carrying a browser `Origin:` header (`403 browser_origin_forbidden`) or a cross-site `Sec-Fetch-Site` (`403 browser_request_forbidden`), serve a DNS-name `Host` other than `localhost` only to callers holding the token (`403 host_not_allowed`), and return `Cache-Control: no-store` and `X-Content-Type-Options: nosniff`.
- **Token Required on Every Request:** The API token is required from loopback callers too (`401 unauthorized` without it), so other local processes, other user accounts, containers and anything forwarded to the port cannot drive the API. `agentRequireAuth: false` is the explicit, documented opt-out.
- **Remote Mode Hardening:** Remote listening needs an explicit `agentBindAddress` and a token of 32+ characters, and repeated wrong tokens from one source are refused with `429` and an increasing back-off (up to 60 s).
- **Constant-Time Auth & Secret Redaction:** Bearer tokens are checked in constant time and automatically redacted (`***REDACTED***`) in `desklux://config`, `GET /api/v1/config`, and `desklux_config(action="get")`, together with any other `token` / `secret` / `password` key at any depth and credentials embedded in URLs. On macOS and Linux `config.json` (which holds the tokens) is written owner-only (`0600`, folder `0700`); a config push to the peer never includes tokens.
- **Mesh Token Bound to Trusted Origins:** The peer-mesh token is only sent over `https://` to origins listed outside the agent-writable config, so changing a peer URL through the API cannot redirect it.
- **Scoped Tokens, Audit Trail & Confirmation:** Named `agentTokens` limit what an integration may do, every call that changes something is written to `agent-audit.jsonl`, and peer changes, config push and lock need a click in the app (see below).
- See [SECURITY.md](SECURITY.md) for the full threat model and vulnerability disclosure policy.

### Agent access control

- **Who is calling:** the owner token `agentRemoteToken` is logged as `default` (all scopes). Each `agentTokens` entry is logged under its `label` with its `scopes`. Unauthenticated loopback callers (only with `agentRequireAuth: false`) are `loopback`, and the local stdio client is `stdio`; both have all scopes.
- **Scopes:** `read` covers `desklux_status`, `desklux_diagnostics` and every `get` / `list` / `ping` / `status` action. `brightness` covers brightness, presets, schedule and sync (`trigger_sync`, auto-sync, primary source). `power` covers display power. `admin` covers everything, including calibration changes, peers, `desklux_config set` and `desklux_sync push_config`.
- **Audit log:** every call that needs more than `read` (allowed, failed or refused) is appended to `agent-audit.jsonl` next to `config.json` (file mode `0600` on macOS and Linux) and rotated to `agent-audit.jsonl.1` at 1 MiB. Each line is one JSON object, format version 1: `{"v":1,"ts":"2026-01-01T12:00:00.000Z","app":"python|windows|macos","transport":"http|rest|stdio","client":"127.0.0.1","token":"default","tool":"desklux_peers","action":"upsert","scope":"admin","outcome":"ok|error|denied","error":null}`. No arguments or token values are logged. The same object is sent to `/api/v1/events` subscribers as an `agent_activity` event, and the tray / menu-bar menu has **Recent Agent Activity…** with the last 20 entries.
- **Confirmation:** with `agentConfirmSensitive: true` (default) the app shows the action, token and client with **Deny** as the default button; no answer within 30 seconds denies (`confirmation_timeout`), a second request while one is open gets `confirmation_busy`, and a refusal gets `confirmation_denied`. Invalid requests are rejected before anyone is asked.
- **Upgrading:** existing configs keep working with the owner token. Headless setups that let agents change peers or push config (the standalone `desklux_mcp.py` server, `DeskLuxWin.exe --mcp` without the tray app) now get `confirmation_unavailable` for those actions until `agentConfirmSensitive` is set to `false`.

---

## AI Authorship & Provenance

This project — including its native platform implementations, embedded & stdio MCP/REST/OpenAPI/SSE server, CLI tooling, test suites, CI workflows, and documentation — was generated and built by **Gemini 4 Neon (Extra High / XHigh reasoning effort)** in **Google Antigravity**, under the direction, testing, and architectural review of Mischa.

---

## Documentation

- [mcp/README.md](mcp/README.md) — MCP Streamable HTTP & stdio setup, 10 tools, 4 resources, 3 prompts, REST/SSE API, and guardrails.
- [llms.txt](llms.txt) — Concise machine-readable index for LLMs and autonomous coding agents.
- [AGENTS.md](AGENTS.md) — Coding-agent workspace map and verification commands.
- [skills/desklux/SKILL.md](skills/desklux/SKILL.md) — Drop-in portable AI agent skill.
- [config/config.schema.json](config/config.schema.json) — JSON Schema for the shared configuration (keys, types, defaults).
- [config/config.example.json](config/config.example.json) — Complete example configuration.
- [SECURITY.md](SECURITY.md) — Local-first threat model, luminance/power guardrails, and vulnerability disclosure policy.
- [CONTRIBUTING.md](CONTRIBUTING.md) — Build, parity, and PR checklist.
- [LICENSE](LICENSE) — MIT License.
