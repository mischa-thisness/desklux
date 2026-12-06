# Contributing to DeskLux

Thank you for your interest in contributing to **DeskLux**!

## Development Setup

### Windows 11 (`windows/DeskLuxWin`)
Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) on Windows 11 (x64):
```powershell
dotnet build windows\DeskLuxWin\DeskLuxWin.csproj -c Release
# Optional full publish + display-off helper build:
cd windows
.\build.ps1 -BuildDisplayOff
```

### macOS (`macos/DeskLux`)
Requires macOS 14+ (Apple Silicon) and Xcode Command Line Tools (`swiftc`):
```bash
cd macos/DeskLux
./build.sh --with-display-off
```

### Universal Python MCP Server (`mcp/desklux_mcp.py`)
Requires Python 3.9+ (zero third-party packages):
```bash
python3 -m py_compile mcp/desklux_mcp.py windows/bin/desk-off.py macos/cli/desk-brightness macos/cli/desk-off
python3 mcp/desklux_mcp.py --self-test
```
`--self-test` runs inside an isolated temporary directory and never modifies your personal `~/.config/desk-brightness/config.json` or live displays.

## Feature Parity & Engineering Standards

- **Windows ↔ macOS ↔ Python Parity:** Keep config keys (defined once in `config/config.schema.json`), MCP tool names/schemas (10 tools, 4 resources, 3 prompts), REST routes (`/api/v1/*`), and security guardrails consistent across `DeskLuxAgentServer.cs`, `DeskLuxAgentServer.swift`, and `mcp/desklux_mcp.py`.
- **Zero-PII Hygiene:** Never commit personal hostnames, private Tailscale domains, LAN/Tailscale IPs, device serial numbers, tokens, emails, or hardcoded user home directories. Use RFC 5737 / RFC 6598 documentation placeholders (`192.168.1.20`, `100.64.0.10`, `studio-mac`, `desk-pc`, `example.ts.net`) in docs and examples.
- **Direct Hardware & Loopback Transport:** Keep display I/O, peer sync, and MCP control direct on host hardware and private LAN/Tailscale interfaces.

## Pull Request Checklist

1. Confirm `dotnet build windows/DeskLuxWin/DeskLuxWin.csproj -c Release` passes with 0 errors (when touching C#).
2. Confirm `swiftc` builds cleanly on macOS 14+ (when touching Swift).
3. Run `python3 mcp/desklux_mcp.py --self-test` and verify exit code `0`.
4. Verify no personal hostnames, IPs, paths, or secrets appear in `git diff`.
5. Update `README.md`, `mcp/README.md`, `llms.txt`, `config/config.schema.json` and `config/config.example.json` if adding tools or config fields. For a config field: add it to the schema with its default, add the same default to all four loaders, then run `python3 config/validate_config.py --strict config/config.example.json` and pipe each program's `--print-default-config` into `python3 config/validate_config.py --defaults -`. A change that renames, removes or re-types a key also bumps `version` and adds a migration step to each loader.
