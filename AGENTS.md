# DeskLux — Workspace Context for Coding Agents (v1.3.1)

Read `README.md`, `SECURITY.md`, and `mcp/README.md` for architecture, protocol, security guardrails, and setup details.

## Quick Orientation
- **Public Repo (MIT):** `https://github.com/mischa-thisness/desklux`
- **Components:**
  - **Windows (`windows/DeskLuxWin/`, `windows/display-off/`, `windows/bin/`):** `.NET 8` WPF tray app + headless CLI + embedded Streamable HTTP MCP/REST/OpenAPI/SSE server (`DeskLuxAgentServer.cs`, port `18432`) + native `--mcp` stdio mode (`windows/build.ps1`, Raycast scripts in `windows/raycast/`). Controls HDR monitors via Win32 `DisplayConfigSetDeviceInfo(0xFFFFFFEE)` `SDRWhiteLevel`, SDR monitors via `dxva2` DDC/CI `VCP 0x10`, and internal OLED panels via WMI `WmiSetBrightness` + `WmiMonitorBrightnessEvent`.
  - **macOS (`macos/DeskLux/`, `macos/cli/`, `macos/display-off-kbd/`):** SwiftUI/AppKit arm64 menu bar app + headless CLI + embedded POSIX TCP MCP/REST/OpenAPI/SSE server (`DeskLuxAgentServer.swift`, port `18432`, `macos/DeskLux/build.sh`). Communicates with BetterDisplay Pro (`127.0.0.1:55777`) via raw POSIX loopback sockets to prevent macOS NECP policy spam, plus Hammerspoon bindings (`macos/hammerspoon/desklux.lua`), LaunchAgent template (`macos/launchagents/us.thisness.desklux.plist`), and Raycast scripts (`macos/raycast/`).
  - **AI / MCP (`mcp/`, `skills/`, `llms.txt`):** Universal zero-dependency Python 3.9+ stdlib stdio & `--http` MCP server (`mcp/desklux_mcp.py`, `v1.3.1`, with `--self-test` and `--print-config`), portable skill (`skills/desklux/SKILL.md`), and embedded endpoints (`http://127.0.0.1:18432/mcp`, `/openapi.json`, `/.well-known/agent.json`, `/api/v1/*`, `/api/v1/events`).
- **Shared Configuration & Schema (`config/config.schema.json`):** Both macOS and Windows share `~/.config/desk-brightness/config.json` (single definition in `config/config.schema.json`, example in `config/config.example.json`, override via `DESKLUX_CONFIG_PATH`). When adding or changing a config key, edit the schema first, then the defaults in `DeskLuxConfig.cs`, `DeskLuxConfig.swift`, `mcp/desklux_mcp.py`, and `macos/cli/desk-brightness`; CI compares each program's `--print-default-config` output with the schema. Loaders never overwrite an unreadable `config.json` with defaults and preserve unknown keys. Peer workstations use a symmetrical `peers` array (`name`, `os`, `url`, `tailscaleIp`, `enabled`) so configs can be pushed verbatim between machines without inverting local/peer identities. Never commit personal hostnames, Tailscale FQDNs, LAN IPs, or tokens.
- **Security Guardrails (Audit PR #1):**
  - **Fail-Closed Kill Switch & Tool Dispatcher:** `agentMcpEnabled` is enforced fail-closed inside the tool dispatcher (not just at the HTTP edge); non-boolean guardrail values are rejected rather than coerced to enabled.
  - **Trusted Peer Mesh Origins:** Peer mesh auth tokens are sent only to trusted `https://` peer origins, never downgraded or leaked to arbitrary URLs.
  - **Loopback Boundary:** Embedded MCP/REST servers bind `127.0.0.1:18432` by default, reject browser `Origin:` headers (`403`), set `Cache-Control: no-store`, and redact tokens in `desklux://config`.
- **Peer-originated changes (`--local`):** A machine pushes brightness to its peer by running the peer's CLI with `--local`. A `--local` verb tells the running app to refresh local displays only (Windows: named event `Local\DeskLuxWin_RefreshLocal_v1`; macOS: the `us.thisness.desklux.refresh` distributed notification with object `"local"`), so the receiver never queries the sender back. Keep that property when adding verbs: a `--local` code path must not trigger a peer status query.
- **Verification Commands:**
  - Windows build: `dotnet build windows/DeskLuxWin/DeskLuxWin.csproj -c Release`
  - Python compile & isolated self-test: `python3 mcp/desklux_mcp.py --self-test`
  - macOS build (on Apple Silicon macOS 14+): `cd macos/DeskLux && ./build.sh`
