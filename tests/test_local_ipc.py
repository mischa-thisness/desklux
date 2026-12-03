"""Same-session IPC only drives UI.

Windows named events and macOS distributed notifications can be sent by any process in the
logon session, so the running apps must not turn displays off (or do anything else the agent
guardrails restrict) when one arrives. `--displays-off` runs the action in the CLI process.
These are source checks because neither app can run hermetically here.
"""
from __future__ import annotations

import re

from conftest import REPO_ROOT

APP_XAML = REPO_ROOT / "windows/DeskLuxWin/App.xaml.cs"
CLI_RUNNER = REPO_ROOT / "windows/DeskLuxWin/Services/CliRunner.cs"
MAC_MAIN = REPO_ROOT / "macos/DeskLux/Sources/main.swift"
MAC_COORD = REPO_ROOT / "macos/DeskLux/Sources/DeskLuxCoordinator.swift"

POWER_CALLS = ("TurnOffAllDisplaysKeepAwake", "turnOffAllDisplaysKeepAwake", "WakeAllDisplays", "Lock")


def _read(path):
    return path.read_text(encoding="utf-8")


def test_windows_tray_registers_no_display_power_event():
    src = _read(APP_XAML)
    handlers = re.findall(r"RegisterIpcEvent\(CliRunner\.(\w+),(.*?)\);", src, re.S)
    assert handlers, "expected the UI events to be registered"
    for name, body in handlers:
        assert "DisplaysOff" not in name
        for call in POWER_CALLS:
            assert call not in body, f"{name} handler calls {call}"


def test_windows_cli_has_no_display_power_event():
    src = _read(CLI_RUNNER)
    assert "DisplaysOff_v1" not in src
    assert "displays-off-ipc" not in src


def test_macos_command_observer_ignores_display_power():
    src = _read(MAC_MAIN)
    start = src.index("forName: DeskLuxNotifications.command")
    body = src[start:src.index("distWillApplyObserver", start)]
    assert '"displays-off"' not in body
    for call in POWER_CALLS:
        assert call not in body


def test_macos_cli_does_not_post_displays_off():
    src = _read(MAC_COORD)
    start = src.index("static func tryRunIfCLI")
    body = src[start:src.index("private static func flagValue", start)]
    assert 'action = "displays-off"' not in body
    assert 'args.contains("--displays-off") { return "displays-off" }' in src
