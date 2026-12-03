"""Argv contract for display power.

mcp/desklux_mcp.py builds the desk-off command line for its standalone fallback; the
argv must parse with the real argparse parser of the script it runs and mean what the
tool call asked for. A wrong flag makes argparse exit 2; an ignored scope flag sleeps
displays the caller did not ask for.
"""
from __future__ import annotations

import itertools
import json
import subprocess
import sys
from pathlib import Path

import pytest

ACTIONS = ("displays_wake", "displays_off_awake", "desk_off")
SCOPES = ("all", "local", "peer")


def _parse(parser, argv):
    try:
        return parser.parse_args(argv)
    except SystemExit as exc:  # argparse reports bad flags by exiting with code 2
        pytest.fail(f"argv {argv!r} rejected by {parser.prog} (exit {exc.code})")


def _scope_fields(os_key, ns):
    """(skip_local, skip_peer) in machine-neutral terms for each script's dest names."""
    if os_key == "windows":
        return ns.no_legion, ns.no_mac
    return ns.no_mac, ns.no_legion


def _parsers(win_desk_off, mac_desk_off):
    return {"windows": win_desk_off.build_parser(), "macos": mac_desk_off.build_parser()}


@pytest.mark.parametrize("os_key", ["windows", "macos"])
@pytest.mark.parametrize(
    "action,scope,keep_awake,mute,lock,sync_peer",
    [
        combo
        for combo in itertools.product(ACTIONS, SCOPES, (False, True), (False, True), (False, True), (True, False))
    ],
)
def test_generated_argv_parses_and_means_what_was_asked(
    mcp, win_desk_off, mac_desk_off, os_key, action, scope, keep_awake, mute, lock, sync_peer
):
    argv, err = mcp.build_desk_off_argv(
        os_key, action, scope, keep_awake=keep_awake, mute_sonos=mute, lock=lock, delay_ms=310, sync_peer=sync_peer
    )
    if lock and action != "displays_wake" and (os_key == "macos" or scope == "peer"):
        # macOS cannot lock, and from Windows the peer is the Mac, so a peer-only lock is refused.
        assert argv is None and err == "lock_unsupported_on_macos"
        return
    assert err is None and argv is not None

    ns = _parse(_parsers(win_desk_off, mac_desk_off)[os_key], argv)
    assert ns.json is True
    skip_local, skip_peer = _scope_fields(os_key, ns)
    assert skip_local == (scope == "peer")
    assert skip_peer == (scope == "local" or (scope == "all" and not sync_peer))
    assert not (skip_local and skip_peer), "a request must never skip both machines"
    assert ns.dry_run is False

    if action == "displays_wake":
        assert ns.wake is True
        return
    assert ns.wake is False
    assert ns.delay == 310
    assert ns.keep_awake == keep_awake
    assert ns.no_mute == (not mute)
    if os_key == "windows":
        assert ns.lock == lock


@pytest.mark.parametrize("os_key", ["windows", "macos"])
def test_scope_peer_never_touches_local_displays(mcp, win_desk_off, mac_desk_off, os_key):
    for action in ACTIONS:
        argv, err = mcp.build_desk_off_argv(
            os_key, action, "peer", keep_awake=True, mute_sonos=False, lock=False, delay_ms=0
        )
        assert err is None
        ns = _parse(_parsers(win_desk_off, mac_desk_off)[os_key], argv)
        assert _scope_fields(os_key, ns) == (True, False)


def test_rejects_unknown_scope_action_and_platform(mcp):
    kw = dict(keep_awake=False, mute_sonos=False, lock=False, delay_ms=0)
    assert mcp.build_desk_off_argv("windows", "desk_off", "everything", **kw) == (None, "invalid_scope")
    assert mcp.build_desk_off_argv("windows", "reboot", "all", **kw) == (None, "invalid_action")
    assert mcp.build_desk_off_argv("linux", "desk_off", "all", **kw) == (None, "desk_off_unsupported_on_linux")


def test_negative_delay_is_clamped(mcp, win_desk_off):
    argv, _ = mcp.build_desk_off_argv(
        "windows", "desk_off", "all", keep_awake=False, mute_sonos=True, lock=False, delay_ms=-5
    )
    assert _parse(win_desk_off.build_parser(), argv).delay == 0


@pytest.mark.parametrize("os_key", ["windows", "macos"])
def test_scripts_exist_where_the_fallback_runs_them(mcp, os_key):
    assert mcp.desk_off_script_path(os_key).is_file()


@pytest.mark.parametrize(
    "os_key,args,expected_tail",
    [
        ("windows", {"action": "displays_wake", "scope": "peer"}, ["--wake", "--json", "--no-local"]),
        ("windows", {"action": "desk_off", "scope": "local", "delay_ms": 400, "lock": True},
         ["--json", "--delay", "400", "--lock", "--no-peer"]),
        ("macos", {"action": "displays_off_awake", "scope": "peer"},
         ["--json", "--delay", "220", "--keep-awake", "--no-mute", "--no-local"]),
    ],
)
def test_fallback_runs_the_platform_script(mcp, monkeypatch, os_key, args, expected_tail):
    calls = []

    def fake_run(cmd, **kwargs):
        calls.append(cmd)
        return subprocess.CompletedProcess(cmd, 0, stdout='{"ok": true}', stderr="")

    cfg = mcp.load_config()
    cfg["agentAllowDisplayPower"] = True
    cfg["agentAllowLock"] = True
    mcp.save_config(cfg)
    monkeypatch.setattr(mcp, "host_os_key", lambda: os_key)
    monkeypatch.setattr(mcp, "_no_hardware", lambda: False)
    monkeypatch.setattr(mcp.subprocess, "run", fake_run)

    core = mcp.DeskLuxAgentCore(port=0)
    asked = []
    core.confirm_handler = lambda req: asked.append(req["reason"]) or True  # a lock waits for the user's click
    ok, res = core._exec_display_power(args)
    assert ok and res["ok"] and res["result"] == {"ok": True}
    assert asked == (["lock"] if args.get("lock") else [])
    assert len(calls) == 1
    cmd = calls[0]
    assert cmd[0] == sys.executable
    assert Path(cmd[1]) == mcp.desk_off_script_path(os_key)
    assert cmd[2:] == expected_tail


def test_fallback_reports_macos_lock_as_unsupported(mcp, monkeypatch):
    cfg = mcp.load_config()
    cfg["agentAllowDisplayPower"] = True
    cfg["agentAllowLock"] = True
    mcp.save_config(cfg)
    monkeypatch.setattr(mcp, "host_os_key", lambda: "macos")
    monkeypatch.setattr(mcp, "_no_hardware", lambda: False)
    monkeypatch.setattr(mcp.subprocess, "run", lambda *a, **k: pytest.fail("must not run"))
    ok, res = mcp.DeskLuxAgentCore(port=0)._exec_display_power({"action": "desk_off", "lock": True})
    assert not ok and res["error"] == "lock_unsupported_on_macos"


def test_macos_lock_dry_run_reports_unsupported(mcp, monkeypatch):
    """A dry run must not claim success for a request the real call rejects."""
    monkeypatch.setattr(mcp, "host_os_key", lambda: "macos")
    core = mcp.DeskLuxAgentCore(port=0)
    ok, res = core._exec_display_power({"action": "desk_off", "lock": True, "dry_run": True})
    assert not ok and res["error"] == "lock_unsupported_on_macos"
    ok, res = core._exec_display_power({"action": "displays_wake", "lock": True, "dry_run": True})
    assert ok and res["dry_run"] is True


NATIVE_CONTRACT = json.loads(
    (Path(__file__).resolve().parent.parent / "spec" / "contracts" / "desk-off-argv.json").read_text(encoding="utf-8")
)


@pytest.mark.parametrize(
    "os_key,case",
    [pytest.param(os_key, c, id=f"{os_key}-{c['name']}") for os_key in ("windows", "macos") for c in NATIVE_CONTRACT[os_key]],
)
def test_native_app_argv_contract(win_desk_off, mac_desk_off, os_key, case):
    """The argv DeskLuxWin/DeskLux.app build (fixture asserted by xUnit) parses and means what its input says."""
    ns = _parse(_parsers(win_desk_off, mac_desk_off)[os_key], case["argv"])
    inp = case["input"]
    assert _scope_fields(os_key, ns) == (not inp["includeLocal"], not inp["includePeer"])
    assert ns.json is True
    if case["kind"] == "wake":
        assert ns.wake is True
        return
    assert ns.wake is False
    assert ns.delay == max(0, min(30000, inp["delayMs"]))
    assert ns.keep_awake == inp["keepAwake"]
    assert ns.no_mute == (not inp["muteSonos"])
    assert ns.dry_run == inp["dryRun"]
    if os_key == "windows":
        assert ns.lock == inp["lockWorkstation"]


def test_windows_script_peer_desk_off_command_parses_on_macos(win_desk_off, mac_desk_off):
    """desk-off.py sleeps the Mac by running the Mac's desk-off with a fixed flag string."""
    import shlex

    assert win_desk_off.MAC_DESK_OFF_BASE.endswith(" " + win_desk_off.MAC_DESK_OFF_FLAGS)
    base = shlex.split(win_desk_off.MAC_DESK_OFF_FLAGS)
    for extra in ([], ["--keep-awake"], ["--dry-run"], ["--keep-awake", "--dry-run"]):
        ns = _parse(mac_desk_off.build_parser(), base + extra)
        assert ns.no_legion is True and ns.no_mute is True
    wake = _parse(mac_desk_off.build_parser(), shlex.split(win_desk_off.MAC_DESK_WAKE_FLAGS))
    assert wake.wake is True and wake.no_legion is True


def test_windows_peer_only_lock_is_refused(mcp, monkeypatch):
    """From Windows the peer is the Mac, which cannot lock: refuse instead of reporting ok."""
    cfg = mcp.load_config()
    cfg["agentAllowDisplayPower"] = True
    cfg["agentAllowLock"] = True
    mcp.save_config(cfg)
    monkeypatch.setattr(mcp, "host_os_key", lambda: "windows")
    monkeypatch.setattr(mcp.subprocess, "run", lambda *a, **k: pytest.fail("must not run"))
    core = mcp.DeskLuxAgentCore(port=0)
    for dry_run in (True, False):
        ok, res = core._exec_display_power({"action": "desk_off", "scope": "peer", "lock": True, "dry_run": dry_run})
        assert not ok and res["error"] == "lock_unsupported_on_macos"


def _run_win_desk_off(win_desk_off, monkeypatch, capsys, argv):
    monkeypatch.setattr(sys, "argv", ["desk-off.py", *argv])
    monkeypatch.setattr(win_desk_off, "log", lambda msg: None)
    monkeypatch.setattr(win_desk_off, "mute_sonos_beam", lambda dry_run: {"ok": True, "skipped": True})
    monkeypatch.setattr(win_desk_off, "sleep_mac_displays", lambda *a, **k: {"ok": True, "peer": "mac"})
    monkeypatch.setattr(win_desk_off, "sleep_legion_displays", lambda **k: {"ok": True, "lock": k.get("lock")})
    code = win_desk_off.main()
    return code, json.loads(capsys.readouterr().out)


def test_windows_script_reports_lock_per_host(win_desk_off, monkeypatch, capsys):
    """--lock locks only Windows; the result must say the Mac peer was not locked."""
    code, out = _run_win_desk_off(win_desk_off, monkeypatch, capsys, ["--lock", "--json"])
    assert code == 0 and out["ok"] is True
    assert out["local"]["lock"] is True
    assert out["lock"] == {"local": "requested", "peer": "lock_unsupported_on_macos"}

    code, out = _run_win_desk_off(win_desk_off, monkeypatch, capsys, ["--lock", "--no-peer", "--json"])
    assert code == 0 and out["lock"] == {"local": "requested", "peer": "not_run"}

    code, out = _run_win_desk_off(win_desk_off, monkeypatch, capsys, ["--json"])
    assert code == 0 and "lock" not in out


def test_windows_script_refuses_peer_only_lock(win_desk_off, monkeypatch, capsys):
    monkeypatch.setattr(win_desk_off, "sleep_mac_displays", lambda *a, **k: pytest.fail("must not run"))
    monkeypatch.setattr(sys, "argv", ["desk-off.py", "--lock", "--no-local", "--json"])
    code = win_desk_off.main()
    out = json.loads(capsys.readouterr().out)
    assert code == 2 and out["ok"] is False and out["error"] == "lock_unsupported_on_macos"


def test_windows_script_never_sends_lock_to_the_mac(win_desk_off, mac_desk_off):
    """The Mac's desk-off has no --lock; sending one would make argparse exit 2 on the peer."""
    import shlex

    assert "--lock" not in shlex.split(win_desk_off.MAC_DESK_OFF_FLAGS)
    with pytest.raises(SystemExit):
        mac_desk_off.build_parser().parse_args(["--lock"])
