"""Helper and peer paths follow the install layout of windows/install.ps1 and macos/install.sh.

Helpers are resolved next to the program that runs them (install folder or app bundle), with
the hand-copied ~/.local/bin location of older installs as the fallback. Commands sent to the
peer run the installed program first; a checkout at a fixed path is only a legacy fallback.
"""
from __future__ import annotations

import os
import re

import pytest

WIN_INSTALL_DIR = r"%LOCALAPPDATA%\Programs\DeskLux"


def _touch(path):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(b"")
    os.chmod(path, 0o755)
    return path


def _cmd_if_exist(command: str):
    """Split `if exist "A" ("A" args) else ("B" args)` into (A, args, B, args)."""
    m = re.fullmatch(r'if exist "([^"]+)" \("\1" ([^()"]*)\) else \("([^"]+)" ([^()"]*)\)', command)
    assert m, f"unexpected peer command shape: {command}"
    return m.group(1), m.group(2), m.group(3), m.group(4)


def test_windows_display_off_prefers_its_own_folder(win_desk_off, tmp_path):
    script_dir = tmp_path / "Programs" / "DeskLux"
    home = tmp_path / "home"
    legacy = _touch(home / ".local" / "bin" / "display-off.exe")
    assert win_desk_off.find_display_off_exe(script_dir, home) == legacy
    installed = _touch(script_dir / "display-off.exe")
    assert win_desk_off.find_display_off_exe(script_dir, home) == installed


def test_windows_display_off_in_checkout_uses_publish_folder(win_desk_off, tmp_path):
    script_dir = tmp_path / "windows" / "bin"
    script_dir.mkdir(parents=True)
    published = _touch(tmp_path / "windows" / "DeskLuxWin" / "publish" / "display-off.exe")
    assert win_desk_off.find_display_off_exe(script_dir, tmp_path / "home") == published


def test_windows_display_off_missing_reports_install_location(win_desk_off, tmp_path):
    script_dir = tmp_path / "Programs" / "DeskLux"
    assert win_desk_off.find_display_off_exe(script_dir, tmp_path / "home") == script_dir / "display-off.exe"


def test_mac_display_off_kbd_prefers_the_running_bundle(mac_desk_off, tmp_path):
    contents = tmp_path / "DeskLux.app" / "Contents"
    script = contents / "Resources" / "bin" / "desk-off"
    home = tmp_path / "home"
    legacy = _touch(home / ".local" / "bin" / "display-off-kbd")
    if not (mac_desk_off.APP_HELPERS / "display-off-kbd").exists():
        assert mac_desk_off.find_display_off_kbd(script, home) == legacy
    bundled = _touch(contents / "Helpers" / "display-off-kbd")
    assert mac_desk_off.find_display_off_kbd(script, home) == bundled


def test_mac_display_off_kbd_outside_a_bundle_never_uses_the_checkout(mac_desk_off, tmp_path):
    script = tmp_path / "repo" / "macos" / "cli" / "desk-off"
    _touch(tmp_path / "repo" / "macos" / "Helpers" / "display-off-kbd")
    found = mac_desk_off.find_display_off_kbd(script, tmp_path / "home")
    assert tmp_path / "repo" not in found.parents


@pytest.mark.parametrize("args", ["status --local --json", "set 240 --display legion --raw --local --json"])
def test_mac_cli_runs_installed_windows_peer_exe_first(mac_desk_brightness, args):
    first, args1, legacy, args2 = _cmd_if_exist(mac_desk_brightness.peer_win_command(args.split()))
    assert first == WIN_INSTALL_DIR + r"\DeskLuxWin.exe"
    assert legacy.endswith(r"\publish\DeskLuxWin.exe")
    assert args1 == args2 == args


@pytest.mark.parametrize("args", ["--now", "--now --keep-awake --dry-run", "--wake"])
def test_mac_desk_off_runs_installed_windows_display_off_first(mac_desk_off, args):
    first, args1, legacy, args2 = _cmd_if_exist(mac_desk_off.win_display_off_cmd(args.split()))
    assert first == WIN_INSTALL_DIR + r"\display-off.exe"
    assert legacy == r"%USERPROFILE%\.local\bin\display-off.exe"
    assert args1 == args2 == args


def test_windows_desk_off_runs_bundled_mac_desk_off_first(win_desk_off):
    cmd = win_desk_off.MAC_DESK_OFF
    assert cmd.startswith("D=/Applications/DeskLux.app/Contents/Resources/bin/desk-off; ")
    assert '"$HOME/.local/bin/desk-off"' in cmd
    assert cmd.endswith('"$D"')


def test_dev_build_lookup_is_framework_agnostic(mcp, tmp_path):
    release = tmp_path / "bin" / "Release"
    assert mcp._dev_build_exes(release) == []
    old = _touch(release / "net8.0-windows" / "DeskLuxWin.exe")
    new = _touch(release / "net10.0-windows" / "DeskLuxWin.exe")
    _touch(release / "net10.0-windows" / "other.exe")
    # Newest target framework first (numeric, not string order: net10 > net8).
    assert mcp._dev_build_exes(release) == [new, old]
