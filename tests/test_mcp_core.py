"""Python MCP server: protocol, tools and config handling as individual pytest cases.

Each test gets its own throwaway config file. Nothing binds a fixed port; the full
--self-test (which also exercises the HTTP listener on port 0) runs as one case at the end.
"""
from __future__ import annotations

import json
import shutil
from pathlib import Path

import pytest

REPO_ROOT = Path(__file__).resolve().parent.parent


@pytest.fixture()
def core(mcp, tmp_path, monkeypatch):
    monkeypatch.setenv("DESKLUX_CONFIG_PATH", str(tmp_path / "config.json"))
    monkeypatch.setenv("DESKLUX_NO_HARDWARE", "1")
    monkeypatch.setenv("DESKLUX_STANDALONE", "1")
    monkeypatch.delenv("DESKLUX_MCP_TOKEN", raising=False)
    monkeypatch.delenv("DESKLUX_REQUIRE_TOKEN", raising=False)
    monkeypatch.setattr(mcp, "_LAST_GOOD_CONFIG", None, raising=False)
    return mcp.DeskLuxAgentCore(port=0)


def rpc(core, method, params=None, id_=1):
    msg = {"jsonrpc": "2.0", "id": id_, "method": method}
    if params is not None:
        msg["params"] = params
    return core.process_jsonrpc(msg)


def call_tool(core, name, arguments):
    res = rpc(core, "tools/call", {"name": name, "arguments": arguments})["result"]
    return (not res["isError"]), res["structuredContent"]


@pytest.mark.parametrize("proto", ["2024-11-05", "2026-01-26"])
def test_initialize_echoes_supported_protocol(core, proto):
    assert rpc(core, "initialize", {"protocolVersion": proto})["result"]["protocolVersion"] == proto


def test_notifications_get_no_reply_and_ping_answers(core):
    assert core.process_jsonrpc({"jsonrpc": "2.0", "method": "notifications/initialized"}) is None
    assert rpc(core, "ping")["result"] == {}


def test_discovery_counts_and_annotations(core):
    tools = rpc(core, "tools/list")["result"]["tools"]
    assert len(tools) == 10
    assert all("readOnlyHint" in t["annotations"] for t in tools)
    assert len(rpc(core, "resources/list")["result"]["resources"]) == 4
    prompts = rpc(core, "prompts/list")["result"]["prompts"]
    assert {p["name"] for p in prompts} == {"match-desk-lighting", "oled-night-mode", "calibrate-displays"}


def test_config_resource_redacts_token(core, mcp):
    cfg = mcp.load_config()
    cfg["agentRemoteToken"] = "test-secret-token-xyz"
    mcp.save_config(cfg)
    text = rpc(core, "resources/read", {"uri": "desklux://config"})["result"]["contents"][0]["text"]
    assert "test-secret-token-xyz" not in text and "***REDACTED***" in text


def test_brightness_respects_agent_bounds(core, mcp):
    cfg = mcp.load_config()
    cfg["agentMinNits"], cfg["agentMaxNits"] = 40, 300
    mcp.save_config(cfg)
    ok, err = call_tool(core, "desklux_brightness", {"action": "set_nits", "nits": 450})
    assert not ok and err["error"] == "nits_out_of_agent_bounds"
    ok, res = call_tool(core, "desklux_brightness", {"action": "set_nits", "nits": 180})
    assert ok and res["result"]["target_nits"] == 180
    ok, step = call_tool(core, "desklux_brightness", {"action": "step", "delta": 1})
    assert ok and step["next_nits"] == 205


def test_preset_save_apply_delete(core):
    ok, saved = call_tool(core, "desklux_preset", {"action": "save", "preset": "coding", "nits": 195})
    assert ok and saved["nits"] == 195
    ok, applied = call_tool(core, "desklux_preset", {"action": "apply", "preset": "coding"})
    assert ok and applied["target_nits"] == 195
    ok, _ = call_tool(core, "desklux_preset", {"action": "delete", "preset": "coding"})
    assert ok


def test_display_power_guardrails(core):
    ok, st = call_tool(core, "desklux_display_power", {"action": "status"})
    assert ok and st["agent_allow_lock"] is False
    ok, blocked = call_tool(core, "desklux_display_power", {"action": "desk_off", "lock": True})
    assert not ok and blocked["error"] == "workstation_lock_disabled_by_config"
    ok, dry = call_tool(core, "desklux_display_power", {"action": "displays_off_awake", "scope": "peer", "dry_run": True})
    assert ok and dry["dry_run"] is True and dry["scope"] == "peer"
    ok, bad = call_tool(core, "desklux_display_power", {"action": "displays_wake", "scope": "both", "dry_run": True})
    assert not ok and bad["error"] == "invalid_scope"


def test_schedule_set_and_get(core):
    entries = [{"time": "08:00", "nits": 220}, {"time": "21:00", "nits": 95}]
    ok, res = call_tool(core, "desklux_schedule", {"action": "set", "enabled": True, "mode": "circadian", "entries": entries})
    assert ok and res["schedule"]["mode"] == "circadian"
    ok, got = call_tool(core, "desklux_schedule", {"action": "get"})
    assert ok and got["active_entry_now"] is not None


def test_peer_upsert_rejects_clear_text_url(core):
    ok, rej = call_tool(core, "desklux_peers", {"action": "upsert", "name": "studio-mac", "url": "http://studio-mac.example.ts.net:8443"})
    assert not ok and rej["error"] == "invalid_url_scheme"


def test_kill_switch_blocks_tools(core, mcp):
    cfg = mcp.load_config()
    cfg["agentMcpEnabled"] = False
    mcp.save_config(cfg)
    ok, res = call_tool(core, "desklux_status", {"include_peer": False, "refresh": False})
    assert not ok and res["error"] == "agent_mcp_disabled"


def test_example_config_round_trips_and_validates(core, mcp, tmp_path):
    """config/config.example.json loads, saves and still satisfies config/config.schema.json."""
    from conftest import load_script

    validator = load_script("desklux_validate_config", "config/validate_config.py")
    example = REPO_ROOT / "config" / "config.example.json"
    shutil.copyfile(example, tmp_path / "config.json")
    original = json.loads(example.read_text(encoding="utf-8"))

    cfg = mcp.load_config()
    mcp.save_config(cfg)
    saved = json.loads((tmp_path / "config.json").read_text(encoding="utf-8"))

    assert validator.validate(saved) == []
    for key, value in original.items():
        if key.startswith("$") or key.startswith("_"):
            continue
        assert key in saved, f"{key} dropped by a load/save cycle"
        if key != "version":
            assert saved[key] == value, f"{key} changed by a load/save cycle"


def test_self_test_refuses_to_run_without_asserts(mcp, monkeypatch):
    # Cannot toggle __debug__ at runtime; check the guard is present instead.
    import inspect

    assert "if not __debug__" in inspect.getsource(mcp.run_self_test)


def test_full_self_test_passes(mcp, capsys):
    assert mcp.run_self_test() == 0
    report = json.loads(capsys.readouterr().out)
    assert report["ok"] is True
