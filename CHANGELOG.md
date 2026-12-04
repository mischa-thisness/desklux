# Changelog

All notable changes to **DeskLux** are documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [v1.3.1] — 2026-12-04

### Highlights
- **Audit PR #1 Security & Config Hardening (`9c634ba`):** Never overwrite unreadable `config.json` with defaults, fail-closed kill switch in tool dispatcher, `config.schema.json` CI validation, trusted HTTPS peer origins for mesh token, and peer-originated sync refresh throttling.

### Changed
- **Documentation & Sovereign Studio Visuals (`86e3d24`, `1df5ac3`):** Added Sovereign Studio hero art, hardware icons, architecture schematics, cross-OS showcase screenshots, and an evergreen README hero banner.

## [v1.3.0] — 2026-11-29

### Added
- **Initial MIT Public Release (`e64a4f8`, `4e007c0`, `7012891`):**
  - Cross-OS multi-display nits-calibrated brightness synchronization and instant display-off suite for macOS (`DeskLux.app`) and Windows 11 (`DeskLuxWin`).
  - DDC/CI external monitor control, native laptop backlight parity, unified luminance curve calibration, and coordinated sleep/wake behavior.
  - Embedded Streamable HTTP MCP, REST API v1, OpenAPI 3.1, and SSE server, standalone stdio MCP proxy, portable AI agent skill (`skills/desklux/SKILL.md`), `llms.txt`, `AGENTS.md`, `SECURITY.md`, and `CONTRIBUTING.md`.
