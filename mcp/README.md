# MCP & AI Agent Integration (`desklux` v1.3.0)

`desklux` ships as a **first-class, AI-agent-native multi-display luminance and display-power platform** with zero cloud dependencies. Whenever `DeskLux.app` (macOS), `DeskLuxWin.exe` (Windows 11), or `python3 mcp/desklux_mcp.py --http` is running, it exposes:

- **Embedded Streamable HTTP MCP:** `POST http://127.0.0.1:18432/mcp` (zero runtime dependencies; protocol versions `2024-11-05` through `2026-01-26`)
- **Universal Stdio MCP:** `python3 mcp/desklux_mcp.py` (macOS / Windows / Linux, zero pip packages, live HTTP proxy + full standalone fallback) or native `DeskLuxWin.exe --mcp` (Windows, zero Python needed)
- **Local REST API v1 + OpenAPI 3.1:** `GET http://127.0.0.1:18432/openapi.json` & `/api/v1/*`
- **Live Server-Sent Events (SSE):** `GET http://127.0.0.1:18432/api/v1/events`
- **Agent Discovery Manifest:** `GET http://127.0.0.1:18432/.well-known/agent.json`

Override defaults with `DESKLUX_MCP_PORT`, `DESKLUX_MCP_TOKEN`, `DESKLUX_URL`, or `DESKLUX_CONFIG_PATH`.

---

## 1-Step Client Setup

### Option A — Embedded Streamable HTTP MCP (Recommended · Zero Dependencies)
Works with **Antigravity, Cursor, Claude Code, Codex, Windsurf, OpenAI Agents SDK**. Every HTTP request, loopback included, needs the API token (`agentRemoteToken` in `config.json`, generated on first start). Generate the client config rather than writing it by hand; the output contains the token:
```bash
python3 mcp/desklux_mcp.py --print-config http      # or vscode; DeskLuxWin.exe --mcp-config http; DeskLux mcp-config http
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
**VS Code (`.vscode/mcp.json`):**
```json
{
  "servers": {
    "desklux": {
      "type": "http",
      "url": "http://127.0.0.1:18432/mcp",
      "headers": { "Authorization": "Bearer <agentRemoteToken from config.json>" }
    }
  }
}
```
Upgrading from a version that allowed unauthenticated loopback: HTTP clients configured with only a `url` now get `401 unauthorized`. Re-run the generator and replace the client entry. The stdio servers below read the token from `config.json` and need no change.

### Option B — Stdio MCP (Claude Desktop / Offline Fallback / Zero-Python Windows)
Cross-platform Python 3.9+ stdlib (zero pip installs):
```json
{
  "mcpServers": {
    "desklux": {
      "command": "python3",
      "args": ["/absolute/path/to/desklux/mcp/desklux_mcp.py"]
    }
  }
}
```
Windows native (zero Python required):
```json
{
  "mcpServers": {
    "desklux": {
      "command": "C:\\path\\to\\DeskLuxWin.exe",
      "args": ["--mcp"]
    }
  }
}
```

Before forwarding a request to the running app, the stdio servers check that it holds the API token (`GET /api/v1/server-proof`, an HMAC of a random nonce) and only then send the token. If the check fails, for example because another program holds port 18432 or the app is older than the stdio server, the request gets JSON-RPC error `-32001` and nothing is sent; update the app or set `DESKLUX_STANDALONE=1`. With `DESKLUX_URL` pointing at another machine, use `https://` (for example `tailscale serve`); plain `http://` to a non-loopback address is refused unless `DESKLUX_ALLOW_HTTP_TOKEN=1`.

### CLI Config Generators
```bash
python3 mcp/desklux_mcp.py --print-config [http|stdio|claude|cursor|antigravity|codex|vscode]
# Or using the native desktop binaries:
DeskLuxWin.exe --mcp-config [http|stdio|claude|vscode|python]
/Applications/DeskLux.app/Contents/MacOS/DeskLux mcp-config [http|stdio|claude|cursor|antigravity|codex|vscode]
```

---

## MCP Capabilities

### 10 Tools (with MCP Annotations & `structuredContent`)

| Tool | Read-Only | Destructive | What It Controls |
|---|---|---|---|
| `desklux_status` | Yes | No | Unified live snapshot: all local & peer displays (nits & %), HDR/DDC/WMI/BetterDisplay health, power state, peer RTT, sync mode, schedule, guardrails |
| `desklux_brightness` | No | No | `get`, `set_nits`, `set_percent`, `step`, smooth `ramp`, or `match_all` targeting `all`, `local`, `peer`, `swift`, `retina`, or `legion` (enforces `agent_min_nits`/`agent_max_nits`) |
| `desklux_preset` | No | No | Apply 1-call lighting presets (`darkroom`, `night_oled`, `evening`, `studio`, `match`, `daylight`, `max`, `custom`) or `list`/`save`/`delete` custom presets |
| `desklux_display_power` | No | Yes | `status`, `displays_off_awake`, `displays_wake`, or `desk_off` (with optional `mute_sonos`, opt-in `lock`, `dry_run`) across `all`, `local`, or `peer` |
| `desklux_calibration` | No | Yes | `get`, `upsert_anchor`, `set_curve`, `set_trim`, `reset`, or `push_to_peer` for per-display nits curves and trims |
| `desklux_peers` | No | Yes | `list`, live `ping` (RTT, configured and trusted peers only), `upsert`, or `remove` peer workstations and mesh sync routes |
| `desklux_sync` | No | Yes | `trigger_sync`, `enable_auto_sync`, `disable_auto_sync`, `set_primary_source`, or `push_config` |
| `desklux_schedule` | No | No | `get`, `set`, `enable`, `disable`, `apply_now`, or `clear` time-of-day / circadian schedules |
| `desklux_config` | No | Yes | `get` (secrets redacted) or `set` whitelisted preferences (agent guardrails are read-only) |
| `desklux_diagnostics` | Yes | No | Non-destructive check of CCD/HDR, DDC/CI, WMI, BetterDisplay loopback TCP, peer mesh reachability, power helpers, and config validity |

### 4 Live Resources (`resources/read`)
- `desklux://status` — Full unified state JSON across all local & peer displays
- `desklux://displays` — Connected displays and hardware capabilities
- `desklux://calibration` — Per-display nits calibration curves, anchors, and trims
- `desklux://config` — Current `~/.config/desk-brightness/config.json` (`agentRemoteToken` automatically redacted)

### 3 Built-In Prompts (`prompts/get`)
- `match-desk-lighting` (`target_nits` optional)
- `oled-night-mode` (`nits` optional, default `90`)
- `calibrate-displays` (`anchor_nits` optional, default `240`)

---

## Local REST API v1 & Live SSE

```bash
# Every request needs the API token (agentRemoteToken in config.json)
DESKLUX_TOKEN=$(python3 -c "import json,os;print(json.load(open(os.path.expanduser('~/.config/desk-brightness/config.json')))['agentRemoteToken'])")
AUTH="Authorization: Bearer $DESKLUX_TOKEN"

# Discover capabilities and OpenAPI 3.1 schema
curl -s -H "$AUTH" http://127.0.0.1:18432/.well-known/agent.json
curl -s -H "$AUTH" http://127.0.0.1:18432/openapi.json

# Read unified status or sanitized config
curl -s -H "$AUTH" http://127.0.0.1:18432/api/v1/status
curl -s -H "$AUTH" http://127.0.0.1:18432/api/v1/config

# Smoothly ramp all displays to OLED night lighting
curl -s -X POST http://127.0.0.1:18432/api/v1/brightness \
  -H "$AUTH" -H "Content-Type: application/json" \
  -d '{"action":"ramp","nits":90,"duration_ms":600,"steps":6}'

# Apply a 1-call preset or invoke any MCP tool directly
curl -s -X POST http://127.0.0.1:18432/api/v1/tool/desklux_preset \
  -H "$AUTH" -H "Content-Type: application/json" \
  -d '{"action":"apply","preset":"studio"}'

# Subscribe to real-time SSE state updates
curl -N -H "$AUTH" http://127.0.0.1:18432/api/v1/events
```

---

## Safety & Security Guardrails

- **Luminance Bounds (`agentMinNits` default `15`, `agentMaxNits` default `450`):** Prevents extreme brightness jumps. `"force": true` is honoured only when the user set `"agentAllowForce": true` (default `false`). Agent-submitted calibration curves must stay monotonic, within 25 raw points of the stored curve, and may not lift the raw output at `agentMaxNits` more than 25 points above the factory curve.
- **Guardrails Are Not Agent-Settable:** `desklux_config set` refuses every `agent*` key with `guardrail_not_agent_settable`; they change only when the user edits `config.json`.
- **Scoped Tokens (`agentTokens`):** Named tokens with scopes `read`, `brightness`, `power` or `admin`; calls outside a token's scopes get `insufficient_scope`. `agentRemoteToken` is the owner token with all scopes.
- **Audit Trail:** Every call that needs more than `read` is appended to `agent-audit.jsonl` next to `config.json` (rotated at 1 MiB) and sent as an `agent_activity` SSE event. The format is described in the main README under "Agent access control".
- **Confirmation (`agentConfirmSensitive`, default `true`):** Peer changes, config push (`push_config`, calibration `push_to_peer`) and lock wait up to 30 s for a click in the DeskLux app. This standalone server has no window, so it refuses them with `confirmation_unavailable` unless the user sets `agentConfirmSensitive: false`.
- **Network Identifiers Hidden (`agentShowNetworkDetails`, default `false`):** Network identifiers are hidden from agents by default: peer URLs, tailnet names and LAN or tailnet IP addresses become `<redacted>` in every tool result, resource, REST response and SSE event, because the MCP client may be a hosted model that sends tool results to its provider. Loopback addresses, peer names and `localName` stay visible (choose names that do not identify you). `"agentShowNetworkDetails": true` in `config.json` turns this off; like every `agent*` key it cannot be changed through the agent API.
- **Loopback-Only by Default (`127.0.0.1:18432`):** All HTTP endpoints reject browser `Origin:` headers with `403 browser_origin_forbidden`, cross-site `Sec-Fetch-Site` values with `403 browser_request_forbidden`, and (DNS-rebinding defence) a DNS-name `Host` other than `localhost` from callers without the token with `403 host_not_allowed`, and send `Cache-Control: no-store`.
- **Token Required on Every Request:** Callers send `Authorization: Bearer <token>` (or `X-DeskLux-Token`), checked in constant time; loopback callers are not exempt. The token is `"agentRemoteToken"` (or `DESKLUX_MCP_TOKEN`) and is generated on first start when empty. `"agentRequireAuth": false` (or `DESKLUX_REQUIRE_TOKEN=0`) is the explicit opt-out that restores unauthenticated loopback access; remote callers always need the token.
- **Remote Access:** `"agentAllowRemote": true` plus an IP-literal `"agentBindAddress"` (for example the Tailscale address) lets remote agents connect with the same token, which must then be at least 32 characters; otherwise the server stays on `127.0.0.1`. `desklux_mcp.py --http` uses `agentBindAddress` when `--host` is not given, and refuses a non-loopback `--host` with a shorter token. Traffic is plain HTTP: prefer `tailscale serve` (TLS) in front of the loopback listener.
- **Port Ownership:** The port is bound exclusively on Windows, so no second program can listen alongside the server. When the port is taken, the app tooltips say "Agent API off", `desklux_diagnostics` shows `agent_server.bind_error`, and the apps retry every 30 s; `desklux_mcp.py --http` exits with an error.
- **Connection Limits:** At most 32 concurrent requests (`503 server_busy`), 16 SSE streams (`503 too_many_sse_clients`), 10 s to send a request (`408`), 64 KB of headers (`431`) and 256 KB of body (`413`); bad `Content-Length` values get `400`, unexpected handler errors `500 internal_error`.
- **Failed-Auth Back-Off:** After 5 wrong tokens from one source, further requests from it get `429 too_many_auth_failures` with `Retry-After` (1, 2, 4 ... up to 60 s) until a correct token clears the record.
- **Display Power & Lock Gates:** `"agentAllowDisplayPower"` (default `true`) controls monitor sleep/wake; `"agentAllowLock"` defaults strictly to `false` so agents cannot lock your desktop unless opted in. Both gates apply to `dry_run` calls as well. Locking works on Windows only: macOS hosts answer `lock_unsupported_on_macos`, a Windows `scope: "peer"` lock is refused the same way, and a Windows `scope: "all"` result reports per host in `lock` (`{"local": "requested", "peer": "lock_unsupported_on_macos"}`).
- **Master Kill Switch:** Set `"agentMcpEnabled": false` in `~/.config/desk-brightness/config.json` to immediately return `503 agent_mcp_disabled` on `/mcp` and `/api/v1/*`. The check also runs inside the shared tool dispatcher, so the stdio servers (`desklux_mcp.py`, `DeskLuxWin.exe --mcp`) refuse `tools/call` and `resources/read` with `agent_mcp_disabled` when they fall back to standalone mode. Discovery (`initialize`, `tools/list`, `/openapi.json`, `/.well-known/agent.json`) stays available.
- **Fails Closed on a Broken Config:** If `config.json` cannot be read or parsed, it is left untouched (never replaced with defaults). A process that already loaded a good config keeps using it; a process with no good copy runs with agent control, display power, lock and remote access all disabled until the file is fixed.

---

## Isolated Self-Test

Verify the complete MCP handshake, all 10 tools, 4 resources, 3 prompts, OpenAPI 3.1, Agent Manifest, SSE stream, secret redaction, CSRF `403`, Bearer `401` (including loopback calls without a token), token generation, and kill-switch `503` without touching your real config or monitors:
```bash
python3 mcp/desklux_mcp.py --self-test
```
