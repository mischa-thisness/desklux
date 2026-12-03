"""Agent-facing output hides network identifiers unless agentShowNetworkDetails is true.

Vectors: spec/contracts/network-redaction.json (also asserted by windows/DeskLuxWin.Tests).
The desk-off logs keep only per-part outcomes and rotate at a small size.
"""
from __future__ import annotations

import json

import pytest

from conftest import REPO_ROOT

CONTRACT = json.loads((REPO_ROOT / "spec/contracts/network-redaction.json").read_text(encoding="utf-8"))


@pytest.mark.parametrize("vec", CONTRACT["text_vectors"], ids=lambda v: v["input"][:40] or "empty")
def test_text_vectors(mcp, vec):
    assert mcp.redact_network(vec["input"]) == vec["redacted"]


@pytest.mark.parametrize("vec", CONTRACT["object_vectors"], ids=lambda v: ",".join(sorted(v["input"]))[:40])
def test_object_vectors(mcp, vec):
    original = json.loads(json.dumps(vec["input"]))
    assert mcp.redact_network(vec["input"]) == vec["redacted"]
    assert vec["input"] == original, "redaction must not modify its input"


def test_address_keys_match_contract(mcp):
    assert mcp._NET_ADDRESS_KEYS == frozenset(k.lower() for k in CONTRACT["address_keys"])
    assert mcp.NET_REDACTED == CONTRACT["placeholder"]


@pytest.fixture()
def core(mcp, tmp_path, monkeypatch):
    monkeypatch.setenv("DESKLUX_CONFIG_PATH", str(tmp_path / "config.json"))
    monkeypatch.setenv("DESKLUX_NO_HARDWARE", "1")
    monkeypatch.setenv("DESKLUX_STANDALONE", "1")
    monkeypatch.setattr(mcp, "_LAST_GOOD_CONFIG", None, raising=False)
    return mcp.DeskLuxAgentCore(port=0)


def _set_cfg(mcp, **updates):
    cfg = mcp.load_config()
    cfg.update(updates)
    mcp.save_config(cfg)


def test_tool_results_are_redacted_by_default(mcp, core):
    peer = {"name": "studio-mac", "os": "macos", "url": "https://studio-mac.example.ts.net:8443", "tailscaleIp": "100.64.0.10", "enabled": True}
    _set_cfg(mcp, peers=[peer], sonosIp="192.168.1.20", agentShowNetworkDetails=False)
    ok, listed = core.execute_tool("desklux_peers", {"action": "list"})
    assert ok
    text = json.dumps(listed)
    assert "studio-mac.example.ts.net" not in text and "100.64.0.10" not in text
    assert listed["configured_peers"][0]["name"] == "studio-mac"
    ok, cfg_out = core.execute_tool("desklux_config", {"action": "get"})
    assert ok and cfg_out["config"]["sonosIp"] == "<redacted>"
    res = json.loads(core.read_resource("desklux://config"))
    assert res["sonosIp"] == "<redacted>" and res["peers"][0]["url"] == "https://<redacted>:8443"

    _set_cfg(mcp, agentShowNetworkDetails=True)
    ok, listed = core.execute_tool("desklux_peers", {"action": "list"})
    assert listed["configured_peers"][0]["url"] == peer["url"]


def test_show_network_details_must_be_boolean(mcp):
    with pytest.raises(ValueError):
        mcp.ensure_valid_config({"agentShowNetworkDetails": "true"})


def test_show_network_details_is_never_pushed():
    push = json.loads((REPO_ROOT / "spec/contracts/peer-config-push.json").read_text(encoding="utf-8"))
    assert "agentShowNetworkDetails" in push["never_pushed"]


def test_swift_and_csharp_share_the_rules():
    swift = (REPO_ROOT / "macos/DeskLux/Sources/DeskLuxAgentServer.swift").read_text(encoding="utf-8")
    cs = (REPO_ROOT / "windows/DeskLuxWin/Services/NetworkRedaction.cs").read_text(encoding="utf-8")
    for src in (swift, cs):
        assert "agentShowNetworkDetails" in src or "AgentShowNetworkDetails" in src
        for key in CONTRACT["address_keys"]:
            assert f'"{key.lower()}"' in src, key


RESULTS = {
    "keep_awake": True,
    "sonos_beam": {"ok": True, "ip": "192.168.1.20", "room": "Desk"},
    "peer": {"ok": False, "error": "peer_exec_failed", "peer": "studio-mac", "stdout": "x" * 400},
    "local": {"ok": True, "skipped": False},
    "lock": {"local": "requested", "peer": "lock_unsupported_on_macos"},
    "ok": True,
    "total_ms": 812,
}


@pytest.mark.parametrize("fixture", ["win_desk_off", "mac_desk_off"])
def test_desk_off_log_summary_has_no_identifiers(fixture, request):
    mod = request.getfixturevalue(fixture)
    line = mod.log_summary(RESULTS)
    assert "192.168" not in line and "studio-mac" not in line and "Desk" not in line and "xxx" not in line
    assert "peer=failed(peer_exec_failed)" in line and "sonos_beam=ok" in line
    assert "lock=local:requested,peer:lock_unsupported_on_macos" in line


@pytest.mark.parametrize("fixture", ["win_desk_off", "mac_desk_off"])
def test_desk_off_log_rotates(fixture, request, tmp_path):
    mod = request.getfixturevalue(fixture)
    log = tmp_path / "desk-off.log"
    log.write_bytes(b"x" * (mod.LOG_MAX_BYTES + 1))
    mod.rotate_log(log)
    assert not log.exists() and (tmp_path / "desk-off.log.1").stat().st_size == mod.LOG_MAX_BYTES + 1
    log.write_text("small", encoding="utf-8")
    mod.rotate_log(log)
    assert log.read_text(encoding="utf-8") == "small"
