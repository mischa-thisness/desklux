"""Agent access control in the Python MCP server: named scoped tokens, the audit log of mutating
tool calls and the UI confirmation for peer changes, config push and workstation lock.

Every test uses its own throwaway config (and so its own agent-audit.jsonl) and no hardware.
"""
from __future__ import annotations

import json
import threading

import pytest

OWNER = "test-owner-token-0123456789abcdefghijkl"
READ = "test-read-token-0123456789abcdefghijklmn"
BRIGHT = "test-bright-token-0123456789abcdefghijkl"
POWER = "test-power-token-0123456789abcdefghijklm"


@pytest.fixture()
def core(mcp, tmp_path, monkeypatch):
    monkeypatch.setenv("DESKLUX_CONFIG_PATH", str(tmp_path / "config.json"))
    monkeypatch.setenv("DESKLUX_NO_HARDWARE", "1")
    monkeypatch.setenv("DESKLUX_STANDALONE", "1")
    monkeypatch.delenv("DESKLUX_MCP_TOKEN", raising=False)
    monkeypatch.delenv("DESKLUX_REQUIRE_TOKEN", raising=False)
    monkeypatch.setattr(mcp, "_LAST_GOOD_CONFIG", None, raising=False)
    cfg = mcp.load_config()
    cfg["agentRemoteToken"] = OWNER
    cfg["agentTokens"] = [
        {"label": "dashboard", "token": READ, "scopes": ["read"]},
        {"label": "lights", "token": BRIGHT, "scopes": ["brightness"]},
        {"label": "power-agent", "token": POWER, "scopes": ["power", "brightness"]},
    ]
    mcp.save_config(cfg)
    return mcp.DeskLuxAgentCore(port=0)


def caller(mcp, token):
    allowed, valid, label, scopes = mcp._authorize_caller("127.0.0.1", {"Authorization": f"Bearer {token}"}, mcp.load_config())
    assert allowed and valid
    return mcp.AgentCaller("rest", "127.0.0.1", label, scopes)


# --- scope table ----------------------------------------------------------------------------------

@pytest.mark.parametrize("tool,args,scope", [
    ("desklux_status", {}, "read"),
    ("desklux_diagnostics", {"check_peer": True}, "read"),
    ("desklux_brightness", {}, "read"),
    ("desklux_brightness", {"action": "set_nits", "nits": 100}, "brightness"),
    ("desklux_preset", {"action": "list"}, "read"),
    ("desklux_preset", {}, "brightness"),
    ("desklux_display_power", {}, "read"),
    ("desklux_display_power", {"action": "desk_off"}, "power"),
    ("desklux_calibration", {"action": "get"}, "read"),
    ("desklux_calibration", {"action": "set_trim"}, "admin"),
    ("desklux_peers", {"action": "ping"}, "read"),
    ("desklux_peers", {"action": "upsert"}, "admin"),
    ("desklux_sync", {}, "brightness"),
    ("desklux_sync", {"action": "push_config"}, "admin"),
    ("desklux_schedule", {"action": "SET"}, "brightness"),
    ("desklux_config", {"action": "set"}, "admin"),
    ("desklux_unknown", {"action": "get"}, "admin"),
])
def test_scope_table(mcp, tool, args, scope):
    assert mcp.classify_tool_call(tool, args)[1] == scope


def test_scope_granted_rules(mcp):
    assert mcp.scope_granted(frozenset({"read"}), "read")
    assert not mcp.scope_granted(frozenset({"read"}), "brightness")
    assert mcp.scope_granted(frozenset({"brightness"}), "brightness")
    assert not mcp.scope_granted(frozenset({"brightness"}), "power")
    assert mcp.scope_granted(frozenset({"admin"}), "power")


# --- named tokens ----------------------------------------------------------------------------------

def test_owner_and_named_tokens_resolve_to_labels(core, mcp):
    cfg = mcp.load_config()
    assert mcp.match_agent_token(OWNER, cfg) == ("default", frozenset({"admin"}))
    assert mcp.match_agent_token(READ, cfg) == ("dashboard", frozenset({"read"}))
    assert mcp.match_agent_token("test-unknown-token-0123456789abcdefghij", cfg) is None
    assert mcp._authorize("127.0.0.1", {"Authorization": f"Bearer {BRIGHT}"}, cfg) == (True, True)


@pytest.mark.parametrize("entry", [
    {"label": "short", "token": "test-too-short", "scopes": ["admin"]},
    {"label": "bad label!", "token": "test-" + "x" * 40, "scopes": ["admin"]},
    {"label": "default", "token": "test-" + "x" * 40, "scopes": ["admin"]},
    {"label": "typo", "token": "test-" + "x" * 40, "scopes": ["admn"]},
    {"label": "empty", "token": "test-" + "x" * 40, "scopes": []},
])
def test_malformed_named_tokens_are_ignored(mcp, entry):
    cfg = mcp.ensure_valid_config({"agentTokens": [entry]})
    assert mcp.named_agent_tokens(cfg) == []
    assert mcp.match_agent_token(entry["token"], cfg) is None


@pytest.mark.parametrize("bad", ['"x"', '{"label": "a"}', '[1]', '[{"label": 5}]', '[{"scopes": "admin"}]'])
def test_mistyped_agent_tokens_make_the_config_invalid(mcp, bad):
    with pytest.raises(ValueError):
        mcp.ensure_valid_config(json.loads('{"agentTokens": ' + bad + '}'))


def test_named_tokens_are_redacted(core, mcp):
    out = mcp.sanitize_config(mcp.load_config())
    assert [t["label"] for t in out["agentTokens"]] == ["dashboard", "lights", "power-agent"]
    assert all(t["token"] == "***REDACTED***" for t in out["agentTokens"])
    assert READ not in json.dumps(out) and OWNER not in json.dumps(out)


def test_read_token_cannot_write_and_write_tokens_stay_in_their_scope(core, mcp):
    ok, res = core.execute_tool("desklux_brightness", {"action": "set_nits", "nits": 150}, caller(mcp, READ))
    assert not ok and res["error"] == "insufficient_scope" and res["required_scope"] == "brightness"
    ok, _ = core.execute_tool("desklux_status", {"refresh": False, "include_peer": False}, caller(mcp, READ))
    assert ok
    ok, _ = core.execute_tool("desklux_brightness", {"action": "set_nits", "nits": 150}, caller(mcp, BRIGHT))
    assert ok and mcp.load_config()["targetNits"] == 150
    ok, res = core.execute_tool("desklux_display_power", {"action": "displays_wake", "dry_run": True}, caller(mcp, BRIGHT))
    assert not ok and res["required_scope"] == "power"
    ok, _ = core.execute_tool("desklux_display_power", {"action": "displays_wake", "dry_run": True}, caller(mcp, POWER))
    assert ok
    ok, res = core.execute_tool("desklux_config", {"action": "set", "updates": {"sync_peer": False}}, caller(mcp, POWER))
    assert not ok and res["required_scope"] == "admin"


# --- audit log -------------------------------------------------------------------------------------

def test_mutating_calls_are_audited_reads_are_not(core, mcp):
    events = []
    core.broadcast_sse_event = lambda name, payload: name == "agent_activity" and events.append(payload)
    core.execute_tool("desklux_status", {"refresh": False, "include_peer": False}, caller(mcp, READ))
    core.execute_tool("desklux_brightness", {"action": "set_nits", "nits": 150}, caller(mcp, READ))
    core.execute_tool("desklux_brightness", {"action": "set_nits", "nits": 9999}, caller(mcp, BRIGHT))
    core.execute_tool("desklux_brightness", {"action": "set_nits", "nits": 160}, caller(mcp, BRIGHT))
    entries = mcp.read_audit_entries(10)
    assert [(e["token"], e["outcome"], e["error"]) for e in entries] == [
        ("dashboard", "denied", "insufficient_scope"),
        ("lights", "error", "nits_out_of_agent_bounds"),
        ("lights", "ok", None),
    ]
    first = entries[0]
    assert set(first) == {"v", "ts", "app", "transport", "client", "token", "tool", "action", "scope", "outcome", "error"}
    assert first["v"] == 1 and first["app"] == "python" and first["transport"] == "rest" and first["client"] == "127.0.0.1"
    assert first["tool"] == "desklux_brightness" and first["action"] == "set_nits" and first["scope"] == "brightness"
    assert first["ts"].endswith("Z")
    assert events == entries


def test_audit_log_rotates(core, mcp, monkeypatch):
    monkeypatch.setattr(mcp, "AUDIT_LOG_MAX_BYTES", 600)
    for _ in range(8):
        core.execute_tool("desklux_brightness", {"action": "set_nits", "nits": 150})
    path = mcp.audit_log_path()
    rotated = path.with_name(path.name + ".1")
    assert rotated.is_file() and path.stat().st_size <= 600 and rotated.stat().st_size <= 600
    newest = mcp.read_audit_entries(3)
    assert len(newest) == 3 and newest[-1]["ts"] >= newest[0]["ts"]


def test_audit_entry_cannot_forge_lines(core, mcp):
    forged = "set\n2026-01-01 00:00:00  default@127.0.0.1  peers upsert  ok\n" + "x" * 200
    core.execute_tool("desklux_config", {"action": forged}, caller(mcp, READ))
    core.execute_tool("desklux_made_up\r\ntool", {"action": "get"}, caller(mcp, READ))
    entries = mcp.read_audit_entries(10)
    assert len(entries) == 2
    for e in entries:
        for key in ("tool", "action", "error"):
            assert all(" " <= ch <= "~" for ch in e[key]) and len(e[key]) <= 64
    assert entries[0]["action"].startswith("set2026-01-01")


def test_audit_write_failure_does_not_break_the_tool(core, mcp, monkeypatch):
    monkeypatch.setattr(mcp, "audit_log_path", lambda: mcp.get_config_path().parent)  # a directory: open fails
    ok, _ = core.execute_tool("desklux_brightness", {"action": "set_nits", "nits": 150})
    assert ok


# --- confirmation ----------------------------------------------------------------------------------

UPSERT = {"action": "upsert", "name": "studio", "url": "https://studio.example.ts.net:8443"}


def test_peer_change_without_ui_is_refused(core, mcp):
    ok, res = core.execute_tool("desklux_peers", UPSERT)
    assert not ok and res["error"] == "confirmation_unavailable" and res["confirmation_required"] == "peer_change"
    assert mcp.load_config()["peers"] == []


def test_confirmation_request_names_the_caller(core, mcp):
    asked = []
    core.confirm_handler = lambda req: asked.append(req) or True
    ok, _ = core.execute_tool("desklux_peers", UPSERT, caller(mcp, OWNER))
    assert ok and len(mcp.load_config()["peers"]) == 1
    req = asked[0]
    assert (req["reason"], req["tool"], req["action"], req["token"], req["client"]) == ("peer_change", "desklux_peers", "upsert", "default", "127.0.0.1")
    core.confirm_handler = lambda req: False
    ok, res = core.execute_tool("desklux_peers", {"action": "remove", "name": "studio"})
    assert not ok and res["error"] == "confirmation_denied" and len(mcp.load_config()["peers"]) == 1


def test_calibration_push_to_peer_needs_confirmation(core, mcp):
    # desklux_calibration push_to_peer copies the whole config, like desklux_sync push_config.
    ok, res = core.execute_tool("desklux_calibration", {"action": "push_to_peer"})
    assert not ok and res["error"] == "confirmation_unavailable" and res["confirmation_required"] == "config_push"
    asked = []
    core.confirm_handler = lambda req: asked.append(req) or False
    ok, res = core.execute_tool("desklux_calibration", {"action": "push_to_peer"})
    assert not ok and res["error"] == "confirmation_denied" and asked[0]["reason"] == "config_push"


def test_invalid_peer_input_is_rejected_before_asking(core, mcp):
    asked = []
    core.confirm_handler = lambda req: asked.append(req) or True
    ok, res = core.execute_tool("desklux_peers", {"action": "upsert", "name": "studio", "url": "http://studio.example.ts.net"})
    assert not ok and res["error"] == "invalid_url_scheme" and asked == []
    ok, res = core.execute_tool("desklux_peers", {"action": "remove", "name": "nobody"})
    assert not ok and asked == []


def test_confirmation_times_out_to_deny(core, mcp, monkeypatch):
    monkeypatch.setattr(mcp, "CONFIRM_TIMEOUT_SECONDS", 0.2)
    release = threading.Event()
    core.confirm_handler = lambda req: release.wait(5) or True
    try:
        ok, res = core.execute_tool("desklux_sync", {"action": "push_config"})
    finally:
        release.set()
    assert not ok and res["error"] == "confirmation_timeout" and res["confirmation_required"] == "config_push"


def test_only_one_confirmation_at_a_time(core, mcp):
    started, release = threading.Event(), threading.Event()

    def slow(req):
        started.set()
        return release.wait(5)

    core.confirm_handler = slow
    results = []
    t = threading.Thread(target=lambda: results.append(core.execute_tool("desklux_peers", UPSERT)))
    t.start()
    assert started.wait(5)
    ok, res = core.execute_tool("desklux_sync", {"action": "push_config"})
    release.set()
    t.join(5)
    assert not ok and res["error"] == "confirmation_busy"
    assert results and results[0][0]


def test_handler_exception_denies(core, mcp):
    def boom(req):
        raise RuntimeError("window failed")

    core.confirm_handler = boom
    ok, res = core.execute_tool("desklux_sync", {"action": "push_config"})
    assert not ok and res["error"] == "confirmation_denied"


def test_opt_out_skips_confirmation(core, mcp):
    cfg = mcp.load_config()
    cfg["agentConfirmSensitive"] = False
    mcp.save_config(cfg)
    ok, _ = core.execute_tool("desklux_peers", UPSERT)
    assert ok


def test_confirm_setting_is_a_boolean_guardrail(mcp):
    with pytest.raises(ValueError):
        mcp.ensure_valid_config({"agentConfirmSensitive": "false"})


def test_confirm_setting_is_not_agent_settable(core, mcp):
    ok, res = core.execute_tool("desklux_config", {"action": "set", "updates": {"agent_confirm_sensitive": False}})
    assert not ok and res["error"] == "guardrail_not_agent_settable"
    assert mcp.load_config()["agentConfirmSensitive"] is True
