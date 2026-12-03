# Contributing to DeskLux

Thank you for your interest in contributing to **DeskLux**!

## Development Setup

### Windows 11 (`windows/DeskLuxWin`)
Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (LTS) on Windows 11 (x64); `windows/global.json` pins SDK 10.0.x for commands run from inside `windows`:
```powershell
dotnet build windows\DeskLuxWin\DeskLuxWin.csproj -c Release
# After changing a PackageReference, refresh and commit packages.lock.json (CI restores in locked mode):
dotnet restore windows\DeskLuxWin.Tests\DeskLuxWin.Tests.csproj --force-evaluate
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
The app icon is rendered once into `dist/AppIcon.icns` and reused while it is newer than `build.sh`; pass `--rebuild-icon` to render it again.

### Universal Python MCP Server (`mcp/desklux_mcp.py`)
Requires Python 3.9+ (zero third-party packages):
```bash
python3 -m py_compile mcp/desklux_mcp.py windows/bin/desk-off.py macos/cli/desk-brightness macos/cli/desk-off
python3 mcp/desklux_mcp.py --self-test
```
`--self-test` runs inside an isolated temporary directory and never modifies your personal `~/.config/desk-brightness/config.json` or live displays.

### Tests
All suites run without display hardware, against a throwaway config file, and never bind the live port 18432:
```bash
python3 -m pip install pytest
python3 -m pytest -q tests                                                  # Python: golden curve vectors, argv contracts, MCP core
dotnet test windows/DeskLuxWin.Tests/DeskLuxWin.Tests.csproj -c Release    # C# (Windows): same vectors and contracts, config, REST router
```
- `spec/golden/curve_vectors.json` holds the expected nits curve math for every implementation (C#, Swift, `desklux_mcp.py`, `desk-brightness`). Change a vector only when the new behaviour is intended everywhere.
- `spec/contracts/desk-off-argv.json` lists the command lines the native apps pass to the desk-off scripts; pytest parses each one with the script's own `build_parser()`. Any new desk-off flag or caller needs a case there.
- CI runs the Python self-test and pytest on Ubuntu, Windows and macOS with Python 3.9, 3.13 and the newest release, compiles the Swift app and `macos/display-off-kbd` on a macOS runner and runs the helper's `--self-test`. CodeQL (`.github/workflows/codeql.yml`) analyses the C#, Swift and Python code and the workflows; Dependabot keeps the NuGet packages and the SHA-pinned actions current.

## Feature Parity & Engineering Standards

- **Windows ↔ macOS ↔ Python Parity:** Keep config keys (defined once in `config/config.schema.json`), MCP tool names/schemas (10 tools, 4 resources, 3 prompts), REST routes (`/api/v1/*`), and security guardrails consistent across `DeskLuxAgentServer.cs`, `DeskLuxAgentServer.swift`, and `mcp/desklux_mcp.py`.
- **Zero-PII Hygiene:** Never commit personal hostnames, private Tailscale domains, LAN/Tailscale IPs, device serial numbers, tokens, emails, or hardcoded user home directories. Use RFC 5737 / RFC 6598 documentation placeholders (`192.168.1.20`, `100.64.0.10`, `studio-mac`, `desk-pc`, `example.ts.net`) in docs and examples. `python3 scripts/hygiene_check.py` (also run by CI) flags user home paths, the old `~/Projects/...` checkout path, non-example `*.ts.net` names, bearer literals, IPv4 addresses outside the documented placeholders (`PLACEHOLDER_IPS` in the script, RFC 5737 ranges, loopback) and email addresses outside `example`/`.test`/`.invalid` domains. A line that must keep a flagged literal on purpose carries a `hygiene: allow` comment.
- **No Cloud Dependencies:** Keep all hardware and agent communication local-first.

## Pull Request Checklist

1. Confirm `dotnet build windows/DeskLuxWin/DeskLuxWin.csproj -c Release` passes with 0 errors (when touching C#).
2. Confirm `swiftc` builds cleanly on macOS 14+ (when touching Swift).
3. Run `python3 mcp/desklux_mcp.py --self-test` and `python3 -m pytest -q tests` (plus `dotnet test windows/DeskLuxWin.Tests/DeskLuxWin.Tests.csproj -c Release` when touching C#) and verify they pass.
4. Run `python3 scripts/hygiene_check.py` (it scans tracked and untracked files) and verify no personal hostnames, IPs, paths, or secrets appear in `git diff`.
5. Update `README.md`, `mcp/README.md`, `llms.txt`, `config/config.schema.json` and `config/config.example.json` if adding tools or config fields. For a config field: add it to the schema with its default, add the same default to all four loaders, then run `python3 config/validate_config.py --strict config/config.example.json` and pipe each program's `--print-default-config` into `python3 config/validate_config.py --defaults -`. A change that renames, removes or re-types a key also bumps `version` and adds a migration step to each loader.
