"""macOS desk-off keeps its log in a private per-user folder, never at a fixed /tmp path.

display-off-kbd (Objective-C) applies the same rules to its pid, keep-awake and log files and
checks them in its own --self-test on the macOS CI job.
"""
from __future__ import annotations

import os
import stat
import sys

import pytest

posix_only = pytest.mark.skipif(sys.platform == "win32", reason="POSIX modes, owners and symlinks")


def test_no_fixed_tmp_paths(mac_desk_off):
    from conftest import REPO_ROOT

    for rel in ("macos/cli/desk-off", "macos/display-off-kbd/main.m"):
        src = (REPO_ROOT / rel).read_text(encoding="utf-8")
        assert '"/tmp/' not in src, rel


def test_state_dir_is_created_private(mac_desk_off, tmp_path):
    d = mac_desk_off.private_state_dir(str(tmp_path))
    assert d == tmp_path / "DeskLux" and d.is_dir()
    if sys.platform != "win32":
        assert stat.S_IMODE(os.stat(d).st_mode) == 0o700


@posix_only
def test_state_dir_mode_is_tightened(mac_desk_off, tmp_path):
    (tmp_path / "DeskLux").mkdir(mode=0o777)
    os.chmod(tmp_path / "DeskLux", 0o777)
    d = mac_desk_off.private_state_dir(str(tmp_path))
    assert d is not None and stat.S_IMODE(os.stat(d).st_mode) == 0o700


@posix_only
def test_state_dir_refuses_a_symlink(mac_desk_off, tmp_path):
    target = tmp_path / "elsewhere"
    target.mkdir()
    (tmp_path / "DeskLux").symlink_to(target)
    assert mac_desk_off.private_state_dir(str(tmp_path)) is None


@posix_only
def test_log_is_never_opened_through_a_symlink(mac_desk_off, tmp_path):
    victim = tmp_path / "config.json"
    victim.write_text("{}", encoding="utf-8")
    link = tmp_path / "desk-off.log"
    link.symlink_to(victim)
    assert mac_desk_off.open_private_log(link) is None
    assert victim.read_text(encoding="utf-8") == "{}"


def test_log_file_is_owner_only(mac_desk_off, tmp_path):
    fh = mac_desk_off.open_private_log(tmp_path / "desk-off.log")
    assert fh is not None
    with fh:
        fh.write("x\n")
    if sys.platform != "win32":
        assert stat.S_IMODE(os.stat(tmp_path / "desk-off.log").st_mode) == 0o600
