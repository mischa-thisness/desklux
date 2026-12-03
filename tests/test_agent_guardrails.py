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
