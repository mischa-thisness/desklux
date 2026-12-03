"""Agent guardrails and tool-input validation in the Python MCP server.

The agent API must not be able to widen its own limits (agent* keys, force, curve rewrites,
dry runs past the power gates). Every test uses its own throwaway config and no hardware.
"""
from __future__ import annotations

import pytest


@pytest.fixture()
def core(mcp, tmp_path, monkeypatch):
    monkeypatch.setenv("DESKLUX_CONFIG_PATH", str(tmp_path / "config.json"))
    monkeypatch.setenv("DESKLUX_NO_HARDWARE", "1")
    monkeypatch.setenv("DESKLUX_STANDALONE", "1")
    monkeypatch.setattr(mcp, "_LAST_GOOD_CONFIG", None, raising=False)
    return mcp.DeskLuxAgentCore(port=0)


def call_tool(core, name, arguments):
    res = core.process_jsonrpc({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments}})["result"]
    return (not res["isError"]), res["structuredContent"]


def set_cfg(mcp, **values):
    cfg = mcp.load_config()
    cfg.update(values)
    mcp.save_config(cfg)


# --- SEC-4: guardrails are not agent-settable ---------------------------------------------------

@pytest.mark.parametrize("updates", [
    {"agent_allow_lock": True},
    {"agent_allow_display_power": True},
    {"agent_min_nits": 15, "agent_max_nits": 500},
    {"agent_allow_force": True},
    {"agent_mcp_port": 18555},
    {"agentAllowLock": True},
    {"sync_peer": False, "agent_max_nits": 500},
])
def test_config_set_rejects_guardrail_keys(core, mcp, updates):
    set_cfg(mcp, agentMaxNits=300)
    before = mcp.load_config()
    ok, res = call_tool(core, "desklux_config", {"action": "set", "updates": updates})
    assert not ok and res["error"] == "guardrail_not_agent_settable"
    after = mcp.load_config()
    for key in ("agentMaxNits", "agentMinNits", "agentAllowLock", "agentAllowDisplayPower", "agentAllowForce", "agentMcpPort", "syncPeer"):
        assert after[key] == before[key]


def test_config_set_still_accepts_preferences(core, mcp):
    ok, res = call_tool(core, "desklux_config", {"action": "set", "updates": {"lock_to_swift_max": True}})
    assert ok and res["changed"] == ["lock_to_swift_max"]
    assert mcp.load_config()["lockToSwiftMax"] is True


def test_force_is_ignored_unless_user_allows_it(core, mcp):
    set_cfg(mcp, agentMinNits=40, agentMaxNits=300)
    for tool, args in (
        ("desklux_brightness", {"action": "set_nits", "nits": 450, "force": True}),
        ("desklux_brightness", {"action": "ramp", "nits": 450, "force": True}),
        ("desklux_preset", {"action": "apply", "preset": "custom", "nits": 450, "force": True}),
        ("desklux_sync", {"action": "trigger_sync", "nits": 450, "force": True}),
    ):
        ok, res = call_tool(core, tool, args)
        assert not ok and res["error"] == "nits_out_of_agent_bounds" and res["force_ignored"] is True, tool
    set_cfg(mcp, agentAllowForce=True)
    ok, res = call_tool(core, "desklux_brightness", {"action": "set_nits", "nits": 450, "force": True})
    assert ok, res


def test_allow_force_must_be_a_boolean(core, mcp, tmp_path):
    (tmp_path / "config.json").write_text('{"agentAllowForce": "false"}', encoding="utf-8")
    cfg = mcp.load_config()
    assert cfg["agentAllowForce"] is False and cfg["agentMcpEnabled"] is False


def test_status_reports_allow_force(core):
    ok, st = call_tool(core, "desklux_status", {"include_peer": False, "refresh": False})
    assert ok and st["agent_safety"]["allow_force"] is False


def test_curve_rewrite_cannot_lift_the_ceiling(core, mcp):
    set_cfg(mcp, agentMaxNits=100)
    factory = [list(p) for p in mcp.DEFAULT_CONFIG["displays"]["swift"]["sdrCurve"]]

    def shifted(curve, by):
        return [[x, min(100.0, y + by)] for x, y in curve]

    # One large jump is refused outright.
    ok, res = call_tool(core, "desklux_calibration", {"action": "set_curve", "display": "swift", "curve": shifted(factory, 60)})
    assert not ok and res["error"] == "curve_deviation_too_large"
    # Small steps are allowed, but cannot walk the raw output at agentMaxNits past the ceiling.
    ok, res = call_tool(core, "desklux_calibration", {"action": "set_curve", "display": "swift", "curve": shifted(factory, 24)})
    assert ok, res
    ok, res = call_tool(core, "desklux_calibration", {"action": "set_curve", "display": "swift", "curve": shifted(factory, 48)})
    assert not ok and res["error"] == "curve_exceeds_raw_ceiling"
    assert mcp.load_config()["displays"]["swift"]["sdrCurve"] == shifted(factory, 24)


def test_curve_must_be_monotonic_even_with_force_allowed(core, mcp):
    set_cfg(mcp, agentAllowForce=True)
    ok, res = call_tool(core, "desklux_calibration", {"action": "set_curve", "display": "legion", "curve": [[15, 60], [500, 10]]})
    assert not ok and res["error"] == "curve_not_monotonic"


def test_upsert_anchor_is_bounded(core, mcp):
    ok, res = call_tool(core, "desklux_calibration", {"action": "upsert_anchor", "display": "legion", "reference_nits": 40, "legion_wmi": 100})
    assert not ok and res["error"] in ("curve_deviation_too_large", "curve_not_monotonic")
    assert mcp.load_config()["displays"]["legion"]["wmiCurve"] == mcp.DEFAULT_CONFIG["displays"]["legion"]["wmiCurve"]
    ok, res = call_tool(core, "desklux_calibration", {"action": "upsert_anchor", "display": "legion", "reference_nits": 200, "legion_wmi": 66})
    assert ok, res


def test_dry_run_honours_power_and_lock_gates(core, mcp):
    set_cfg(mcp, agentAllowDisplayPower=False)
    ok, res = call_tool(core, "desklux_display_power", {"action": "displays_off_awake", "dry_run": True})
    assert not ok and res["error"] == "display_power_disabled_by_config"
    set_cfg(mcp, agentAllowDisplayPower=True)
    ok, res = call_tool(core, "desklux_display_power", {"action": "desk_off", "lock": True, "dry_run": True})
    assert not ok and res["error"] == "workstation_lock_disabled_by_config"
    ok, res = call_tool(core, "desklux_display_power", {"action": "desk_off", "dry_run": True})
    assert ok and res["dry_run"] is True


# --- SEC-9: numeric arguments must be finite JSON numbers ----------------------------------------

@pytest.mark.parametrize("tool,args,field", [
    ("desklux_brightness", {"action": "set_nits", "nits": "nan"}, "nits"),
    ("desklux_brightness", {"action": "set_nits", "nits": "200"}, "nits"),
    ("desklux_brightness", {"action": "set_nits", "nits": float("nan")}, "nits"),
    ("desklux_brightness", {"action": "set_nits", "nits": float("inf")}, "nits"),
    ("desklux_brightness", {"action": "set_nits", "nits": True}, "nits"),
    ("desklux_brightness", {"action": "set_percent", "percent": "Infinity"}, "percent"),
    ("desklux_brightness", {"action": "ramp", "nits": 200, "duration_ms": 1e400}, "duration_ms"),
    ("desklux_brightness", {"action": "step", "delta": 10 ** 400}, "delta"),
    ("desklux_display_power", {"action": "status", "delay_ms": "1e300"}, "delay_ms"),
    ("desklux_preset", {"action": "save", "preset": "x", "nits": [200]}, "nits"),
    ("desklux_calibration", {"action": "set_trim", "nits_scale": "NaN"}, "nits_scale"),
    ("desklux_calibration", {"action": "set_curve", "display": "legion", "curve": [[15, 5], [500, "nan"]]}, "curve[1][1]"),
    ("desklux_schedule", {"action": "set", "entries": [{"time": "08:00", "nits": "nan"}]}, "entries[0].nits"),
    ("desklux_sync", {"action": "trigger_sync", "nits": "-inf"}, "nits"),
])
def test_non_finite_or_non_numeric_numbers_are_rejected(core, mcp, tool, args, field):
    before = mcp.load_config()
    ok, res = call_tool(core, tool, args)
    assert not ok and res["error"] == "invalid_number" and res["field"] == field
    assert mcp.load_config() == before


def test_large_finite_numbers_are_clamped_not_crashing(core):
    ok, res = call_tool(core, "desklux_display_power", {"action": "displays_off_awake", "dry_run": True, "delay_ms": 1e300})
    assert ok and res["delay_ms"] == 10000
    ok, res = call_tool(core, "desklux_brightness", {"action": "ramp", "nits": 200, "steps": -1e300, "duration_ms": 1e300})
    assert ok and res["steps"] == 2 and res["duration_ms"] == 5000


# --- SEC-16: Sonos target and peer ping -----------------------------------------------------------

@pytest.mark.parametrize("value", ["127.0.0.1", "8.8.8.8", "sonos.local", "192.168.1.20:80/x", "192.168.001.20", "::1", "10.0.0.1 "])
def test_config_set_rejects_unsafe_sonos_ip(core, mcp, value):
    ok, res = call_tool(core, "desklux_config", {"action": "set", "updates": {"sonos_ip": value, "sync_peer": False}})
    if value == "10.0.0.1 ":
        assert ok and mcp.load_config()["sonosIp"] == "10.0.0.1"
        return
    assert not ok and res["error"] == "invalid_sonos_ip"
    assert mcp.load_config()["sonosIp"] == "" and mcp.load_config()["syncPeer"] is True


@pytest.mark.parametrize("value", ["en0 --data @x", "eth0;id", "a" * 16])
def test_config_set_rejects_unsafe_sonos_interface(core, mcp, value):
    ok, res = call_tool(core, "desklux_config", {"action": "set", "updates": {"sonos_interface": value}})
    assert not ok and res["error"] == "invalid_sonos_interface"


def test_config_set_accepts_lan_sonos_target_and_clearing(core, mcp):
    for ip in ("10.1.2.3", "172.16.0.9", "172.31.255.1", "192.168.0.50", "169.254.10.10"):
        ok, _ = call_tool(core, "desklux_config", {"action": "set", "updates": {"sonos_ip": ip, "sonos_interface": "en0"}})
        assert ok and mcp.load_config()["sonosIp"] == ip
    ok, _ = call_tool(core, "desklux_config", {"action": "set", "updates": {"sonos_ip": "", "sonos_interface": ""}})
    assert ok and mcp.load_config()["sonosIp"] == ""


@pytest.mark.parametrize("module", ["win_desk_off", "mac_desk_off"])
def test_desk_off_skips_unsafe_sonos_target(request, monkeypatch, module):
    script = request.getfixturevalue(module)
    target = ("127.0.0.1:8080/x", "beam") if module == "win_desk_off" else ("127.0.0.1:8080/x", "beam", "")
    monkeypatch.setattr(script, "resolve_sonos_target", lambda: target)
    res = script.mute_sonos_beam(dry_run=True)
    assert res["skipped"] is True and res["reason"].startswith("sonos_ip_invalid")
    assert script.parse_sonos_ip(" 192.168.0.50 ") == "192.168.0.50"
    assert script.parse_sonos_ip("172.32.0.1") is None


def test_mac_desk_off_skips_unsafe_interface(mac_desk_off, monkeypatch):
    monkeypatch.setattr(mac_desk_off, "resolve_sonos_target", lambda: ("192.168.0.50", "beam", "en0 -o /tmp/x"))
    res = mac_desk_off.mute_sonos_beam(dry_run=True)
    assert res["skipped"] is True and res["reason"].startswith("sonos_interface_invalid")


def test_ping_contacts_only_configured_trusted_peers(core, mcp, monkeypatch):
    calls = []
    monkeypatch.setattr(mcp, "_ping_peer_mesh", lambda url, timeout=2.0: calls.append(url) or (False, 7, "boom: secret text"))
    ok, res = call_tool(core, "desklux_peers", {"action": "ping", "name": "nobody"})
    assert not ok and res["error"] == "peer_not_found"
    ok, _ = call_tool(core, "desklux_peers", {"action": "upsert", "name": "studio", "url": "https://studio.example.ts.net:8443"})
    assert ok
    ok, res = call_tool(core, "desklux_peers", {"action": "ping", "name": "studio"})
    assert ok and res["online"] is False and res["detail"] == "peer_not_trusted"
    assert calls == []
    monkeypatch.setenv("DESKLUX_MESH_TRUSTED_ORIGINS", "https://studio.example.ts.net:8443")
    ok, res = call_tool(core, "desklux_peers", {"action": "ping", "name": "studio"})
    assert ok and res["detail"] == "offline" and res["rtt_ms"] == 7
    assert calls == ["https://studio.example.ts.net:8443"]


def test_ping_detail_is_a_fixed_code(mcp, monkeypatch):
    monkeypatch.setenv("DESKLUX_NO_HARDWARE", "0")

    def refuse(*_a, **_k):
        raise OSError("connection refused by host-with-private-name")

    monkeypatch.setattr(mcp.urllib.request.OpenerDirector, "open", refuse)
    assert mcp._ping_peer_mesh("https://studio.example.ts.net:8443")[2] == "unreachable"
