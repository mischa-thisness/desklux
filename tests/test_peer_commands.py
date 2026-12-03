"""Peer-mesh /v1/exec command construction (interim hardening until the DeskLux REST peer transport).

spec/contracts/peer-shell-quoting.json is shared with windows/DeskLuxWin.Tests (PeerShellCommand)."""
from __future__ import annotations

import json
import shlex

import pytest

from conftest import REPO_ROOT

VECTORS = json.loads((REPO_ROOT / "spec" / "contracts" / "peer-shell-quoting.json").read_text(encoding="utf-8"))


@pytest.mark.parametrize("case", VECTORS["bash"], ids=lambda c: repr(c["input"]))
def test_bash_vectors_match_shlex_quote(case):
    # The C# PeerShellCommand.Arg must produce exactly these strings; pin them to shlex.quote here.
    assert shlex.quote(case["input"]) == case["quoted"]
    assert shlex.split(case["quoted"]) == [case["input"]]


def test_mac_desk_off_command_quotes_and_round_trips(win_desk_off):
    flags = shlex.split(win_desk_off.MAC_DESK_OFF_FLAGS)
    cmd = win_desk_off.mac_desk_off_command(flags)
    assert cmd == win_desk_off.MAC_DESK_OFF_BASE
    assert cmd.startswith(win_desk_off.MAC_DESK_OFF + " ")
    assert shlex.split(cmd[len(win_desk_off.MAC_DESK_OFF) + 1 :]) == flags


@pytest.mark.parametrize("bad", ["--x;reboot", "$(id)", "a b", "--json\n", "", "-x", "--X", "250.5"])
def test_mac_desk_off_command_rejects_non_flag_arguments(win_desk_off, bad):
    with pytest.raises(ValueError):
        win_desk_off.mac_desk_off_command(["--json", bad])


def test_sleep_and_wake_send_only_built_commands(win_desk_off, monkeypatch):
    sent: list[str] = []
    monkeypatch.setattr(win_desk_off, "_exec_on_mac", lambda cmd, timeout=3.5: sent.append(cmd) or {"ok": True})
    win_desk_off.sleep_mac_displays(dry_run=True, keep_awake=True)
    win_desk_off.wake_mac_displays()
    assert sent[0] == win_desk_off.MAC_DESK_OFF_BASE + " --keep-awake --dry-run"
    assert sent[1] == f"{win_desk_off.MAC_DESK_OFF} {win_desk_off.MAC_DESK_WAKE_FLAGS}"


@pytest.fixture(params=["mac_desk_off", "mac_desk_brightness"])
def cmd_script(request):
    return request.getfixturevalue(request.param)


@pytest.mark.parametrize("arg", VECTORS["cmd_allowed"])
def test_cmd_allowlist_accepts(cmd_script, arg):
    assert cmd_script.cmd_args([arg]) == arg


@pytest.mark.parametrize("arg", VECTORS["cmd_rejected"])
def test_cmd_allowlist_rejects(cmd_script, arg):
    with pytest.raises(ValueError):
        cmd_script.cmd_args(["--json", arg])


def test_windows_peer_commands_keep_their_shape(mac_desk_off, mac_desk_brightness):
    off = mac_desk_off.win_display_off_cmd(["--now", "--keep-awake"])
    exe, legacy = mac_desk_off.WIN_DISPLAY_OFF_EXE, mac_desk_off.WIN_DISPLAY_OFF_EXE_LEGACY
    assert off == f'if exist "{exe}" ("{exe}" --now --keep-awake) else ("{legacy}" --now --keep-awake)'

    setc = mac_desk_brightness.peer_win_command(["set", "240", "--local", "--json", "--display", "swift"])
    exe, legacy = mac_desk_brightness.PEER_WIN_EXE, mac_desk_brightness.PEER_WIN_EXE_LEGACY
    args = "set 240 --local --json --display swift"
    assert setc == f'if exist "{exe}" ("{exe}" {args}) else ("{legacy}" {args})'


def test_call_peer_refuses_bad_argument_without_network(mac_desk_brightness, monkeypatch):
    monkeypatch.setattr(mac_desk_brightness, "resolve_windows_peer", lambda cfg: ("win-peer", "https://win-peer.example.ts.net:8443"))
    monkeypatch.setattr(mac_desk_brightness, "check_peer_online", lambda name, url: True)
    monkeypatch.setattr(mac_desk_brightness, "read_mesh_token", lambda url: "test-token-not-a-secret")

    def no_network(*_a, **_k):
        raise AssertionError("peer must not be contacted")

    monkeypatch.setattr(mac_desk_brightness, "open_peer", no_network)
    res = mac_desk_brightness.call_peer({}, ["set", "240 & calc"])
    assert res["ok"] is False and "invalid argument" in res["error"]
