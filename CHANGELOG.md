# Changelog

All notable changes to **DeskLux** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Changed
- **Unified WARP v1.0.0 Displays Pillar Cross-Link (`README.md`, `2026-12-16`):** Updated the unified-suite callout to point to [**WARP v1.0.0**](https://github.com/mischa-thisness/warp) (`Inputs · Displays · Sound · Room`, with `:18432` DeskLux MCP compatibility), reflecting the extraction of embedded DeskLux out of [`mischa-thisness/pixel`](https://github.com/mischa-thisness/pixel) `v2.0.0`.
- **OLED × Google Neon Visual Rebrand & Technical Copy Polish (`README.md`, `docs/assets/`, `llms.txt`, `SECURITY.md`, `mcp/README.md`, `skills/`):** Regenerated hero banner, GitHub social preview, luminous vector icon, architecture blueprint, and showcase frames in true `#000000` OLED Neon styling, and refined repo descriptions, badges, and docs to focus on concrete engineering specifications and technical differentiators.
- **Documentation Alignment (`2026-12-05`):** Updated `README.md` version headings to `v1.3.1` and added a cross-link noting DeskLux's embedded **Displays** tab in the unified [`pixel`](https://github.com/mischa-thisness/pixel) v1.5.0 suite.

## [v1.3.1] — 2026-12-04

### Highlights
- **Audit PR #1 Security & Config Hardening (`9c634ba`):** Never overwrite unreadable `config.json` with defaults, fail-closed kill switch in tool dispatcher, `config.schema.json` CI validation, trusted HTTPS peer origins for mesh token, and peer-originated sync refresh throttling.
- **CI & Repo Hygiene (`17b02d3`):** Upgraded CI to Node 24-compatible Actions (`@v7`/`@v6`) with concurrency/timeouts, normalized `.gitattributes`, and added Dependabot & Issue/PR templates.

### Changed
- **Documentation & Visual Showcase (`86e3d24`, `1df5ac3`):** Added hero art, hardware icons, architecture schematics, cross-OS showcase screenshots, and an evergreen README hero banner.

## [v1.3.0] — 2026-11-29

### Added
- **Initial MIT Public Release (`e64a4f8`, `4e007c0`, `7012891`):**
  - Cross-OS multi-display nits-calibrated brightness synchronization and instant display-off suite for macOS (`DeskLux.app`) and Windows 11 (`DeskLuxWin`).
  - DDC/CI external monitor control, native laptop backlight parity, unified luminance curve calibration, and coordinated sleep/wake behavior.
  - Embedded Streamable HTTP MCP, REST API v1, OpenAPI 3.1, and SSE server, standalone stdio MCP proxy, portable AI agent skill (`skills/desklux/SKILL.md`), `llms.txt`, `AGENTS.md`, `SECURITY.md`, and `CONTRIBUTING.md`.
