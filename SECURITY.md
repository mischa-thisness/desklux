# Security Policy

## Local-First Security Architecture

DeskLux is designed to operate with **zero cloud dependencies**. All display luminance control, peer synchronization, and AI agent MCP/REST/SSE interfaces stay strictly on localhost or your private network (such as Tailscale).

### Built-In Guardrails

1. **Loopback-Only by Default (`127.0.0.1:18432`):**
   - Embedded MCP/REST/SSE servers in `DeskLux.app`, `DeskLuxWin.exe`, and `mcp/desklux_mcp.py --http` bind strictly to `127.0.0.1` by default, and still require the API token from loopback callers (see 3).
   - Remote mode needs all of: `agentAllowRemote: true`, an explicit IP-literal `agentBindAddress` (for example this machine's Tailscale address; `0.0.0.0` listens on every network the computer joins and must be chosen on purpose), and an API token of at least 32 characters (the generated one has 43). If any is missing the server stays on `127.0.0.1` and reports the reason as `security.remote_bind_problem` in `/.well-known/agent.json` (`remote_bind_address_missing`, `remote_bind_address_invalid`, `remote_token_too_short`). `desklux_mcp.py --http --host <ip>` applies the same token-length rule and refuses to start otherwise. The macOS app binds IPv4 addresses only.
   - The embedded servers speak plain HTTP. Do not expose remote mode on an untrusted LAN or Wi-Fi: anyone on the segment can read the token. The supported remote path is keeping the listener on loopback and publishing it with `tailscale serve` (TLS, tailnet-only), with the token still required by every client; binding the Tailscale address directly is acceptable because WireGuard encrypts tailnet traffic.
   - Exclusive port: `DeskLuxWin.exe` binds its port with `ExclusiveAddressUse` and `desklux_mcp.py --http` uses `SO_EXCLUSIVEADDRUSE` on Windows (no `SO_REUSEADDR`), so a second program cannot listen on the same port alongside it. If the port is already taken, the apps do not fail silently: the tray tooltip / menu-bar tooltip start with "Agent API off: ...", `desklux_diagnostics` reports `agent_server.running: false` with `bind_error`, and the apps retry every 30 seconds. `desklux_mcp.py --http` exits with an error.
   - Server identity check: `GET /api/v1/server-proof?nonce=<32-128 hex>` is answered without the token with `HMAC-SHA256(token, "desklux-server-proof-v1:" + nonce)`. The stdio servers (`desklux_mcp.py`, `DeskLuxWin.exe --mcp`) check this proof before every proxied request and send the token only to a server that already holds it; a program squatting on the port gets nothing and the MCP client sees error `-32001`. When nothing answers they fall back to standalone mode as before. They never send the token in clear text off the machine: `DESKLUX_URL` must be `https://` or a loopback `http://` URL, unless `DESKLUX_ALLOW_HTTP_TOKEN=1` states that the path is already encrypted (for example a Tailscale address). Redirects are never followed.
   - Failed-auth back-off: a source that presents a wrong token 5 times is refused with `429 too_many_auth_failures` (and `Retry-After`) for 1, 2, 4 ... up to 60 seconds, even with the right token; a correct token clears the record. Requests without any token are answered `401` but not counted, so a stale client cannot lock out others.
2. **Browser CSRF / DNS-Rebinding Protection:**
   - Every HTTP route rejects requests carrying a browser `Origin:` header with `403 Forbidden` (`browser_origin_forbidden`).
   - Cross-site browser requests that carry no `Origin` (an `<img>` tag, a `no-cors` fetch) are rejected by their `Sec-Fetch-Site` header: anything other than `none` or `same-origin` gets `403 browser_request_forbidden`.
   - DNS rebinding: a request whose `Host` is a DNS name other than `localhost` (anything that is not `localhost` or an IP literal) is only served when it carries the valid API token; otherwise `403 host_not_allowed`. A rebinding page cannot send the token, and names used on purpose, such as a `tailscale serve` hostname, keep working because those clients authenticate. With the default `agentRequireAuth: true` the token requirement already blocks these pages; the Host and `Sec-Fetch-Site` checks also protect setups that opted out.
   - All JSON responses include `Cache-Control: no-store` and `X-Content-Type-Options: nosniff`.
3. **Token Required on Every Request, Constant-Time Checks & Automatic Secret Redaction:**
   - Every HTTP request, loopback included, must carry the API token (`agentRemoteToken` or `DESKLUX_MCP_TOKEN`); without it the servers answer `401 unauthorized`. Loopback is not a trust boundary: other local processes, other user accounts, containers, WSL and anything forwarded to the port (`tailscale serve`, `ssh -L/-R`, reverse proxies) all arrive as `127.0.0.1`.
   - When no token is configured, `DeskLux.app`, `DeskLuxWin.exe` and `desklux_mcp.py --http` generate a random 43-character token (32 random bytes) on first start and store it in `config.json`. If it cannot be stored (for example because `config.json` is unreadable), every request is refused. `--print-config` / `--mcp-config` emit HTTP client configs with the `Authorization` header; the stdio MCP servers read the token from `config.json`.
   - `"agentRequireAuth": false` (or `DESKLUX_REQUIRE_TOKEN=0` for one process) is the explicit opt-out that restores unauthenticated loopback access. Even then a loopback caller that presents a token is checked strictly, and non-loopback callers always need the token.
   - Bearer token verification (`Authorization: Bearer <token>` or `X-DeskLux-Token`) uses constant-time comparison (`hmac.compare_digest` in Python, fixed-time byte XOR loops in C# and Swift).
   - `desklux://config`, `GET /api/v1/config`, and `desklux_config(action="get")` always redact `agentRemoteToken` to `***REDACTED***`.
4. **Master Kill Switch & Luminance / Power Guardrails:**
   - `"agentMcpEnabled": false` immediately disables `/mcp` and `/api/v1/*` with `503 Service Unavailable`, and the stdio MCP servers refuse tool calls and resource reads in standalone mode. An unreadable `config.json` is never replaced with defaults; without an earlier good copy in memory, agent control, display power, lock and remote access are all treated as disabled.
   - `"agentMinNits"` (default `15`) and `"agentMaxNits"` (default `450`) clamp autonomous brightness mutations unless `"force": true` is explicitly passed.
   - `"agentAllowDisplayPower"` (default `true`) gates `displays_off_awake` / `desk_off` / `displays_wake`, while `"agentAllowLock"` defaults strictly to `false` so agents cannot lock workstations unless explicitly opted in.
5. **Externalized Runtime Secrets & Zero-PII Configs:**
   - Peer mesh credentials (`~/.config/antigravity-mesh/token`), hostnames, Tailscale FQDNs, and Sonos LAN IPs live strictly outside the repository in `~/.config/desk-brightness/config.json` (or environment variables).
6. **Mesh Token Bound to Trusted Origins:**
   - The peer-mesh token (`~/.config/antigravity-mesh/token` or `DESKLUX_MESH_TOKEN`) authorises command execution on the other workstation, and `peers[].url` / `peerUrl` in `config.json` can be changed through the agent API (`desklux_peers`). The apps, `mcp/desklux_mcp.py` and the `desk-off` / `desk-brightness` scripts therefore send the token only to an `https://` origin (scheme, host and port) that is listed somewhere the agent API cannot write:
     - a peer `url` in the mesh's own `~/.config/antigravity-mesh/peers.json`,
     - a line in `~/.config/antigravity-mesh/desklux-trusted-origins.txt` (one origin per line, `#` starts a comment), for example `https://studio-mac.example.ts.net:8443`,
     - the `DESKLUX_PEER_URL` or `DESKLUX_MESH_TRUSTED_ORIGINS` (comma or space separated) environment variables.
   - A peer whose origin is not on that list is still stored and can be pinged, but the ping is a plain health probe without an `Authorization` header and sync to it is refused with "Peer URL origin is not trusted for the mesh token". `desklux_peers` and `desklux_status` report this as `mesh_token_trusted: false`.
   - `http://` peer URLs, URLs with embedded credentials, a query or a fragment are rejected by `desklux_peers upsert`; an `http://` URL already present in a hand-edited config is never contacted. Peer requests do not follow HTTP redirects.
   - If the agent API was ever reachable by software you do not trust while running a version before this change, rotate the mesh token on both machines.
7. **Installed Binaries, Helpers and Autostart Run Without Elevation:**
   - `windows/install.ps1` installs to `%LOCALAPPDATA%\Programs\DeskLux` (outside the git checkout) and registers the `\DeskLuxWin-Tray` logon task for the current user with `RunLevel Limited`; it checks the registered task and stops if it would run elevated. The tray app therefore runs at the same integrity level as the user, so code planted in a user-writable folder never gains elevation through it. Never re-create the task with "Run with highest privileges".
   - `DeskLuxWin.exe` and `display-off.exe` load their system DLLs (`dxva2`, `shcore`, `user32`, ...) from System32 only (`DefaultDllImportSearchPaths`), not from the application folder.
   - Helpers (`display-off.exe`, `desk-off.py`) are resolved from the app's own folder, with `~/.local/bin` only as a fallback for older installs; a git checkout at a fixed path is never used. Python for `desk-off.py` is taken from the standard python.org install folders only, never from a bare `python` on `PATH`.
   - On macOS, `macos/install.sh` builds `display-off-kbd` into `DeskLux.app/Contents/Helpers` and signs it with the bundle, and links the CLI helpers from `~/.local/bin`. The app is ad-hoc signed without hardened runtime; distributing signed releases (Authenticode on Windows, Developer ID with `--options runtime` on macOS) is not set up yet.
   - If an older setup created `\DeskLuxWin-Tray` with highest privileges or runs the app from a checkout's `publish` folder, delete that task from an elevated prompt (`schtasks /Delete /TN \DeskLuxWin-Tray /F`) and run `windows\install.ps1` from a normal prompt.

## Reporting a Vulnerability

If you discover a security vulnerability in DeskLux (for example, an authentication bypass, CSRF bypass, command injection in CLI/peer bridges, or secret leak):

1. **Do not** open a public GitHub issue with exploit details.
2. Report it privately via [GitHub Security Advisories](https://github.com/mischa-thisness/desklux/security/advisories/new) on `mischa-thisness/desklux`.
3. Include reproduction steps, affected component (`DeskLux.app`, `DeskLuxWin`, `mcp/desklux_mcp.py`, or CLI helpers), and impact assessment.

We aim to acknowledge reports within 72 hours and publish a coordinated fix as quickly as possible.
