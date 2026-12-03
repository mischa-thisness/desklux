"""API authentication of the Python HTTP server: the token is required on loopback by default,
the opt-out is explicit, and a token is generated on first use and carried by HTTP client configs."""
from __future__ import annotations

import json

import pytest

TOKEN = "test-api-token-0123456789abcdefghijklmnop"


@pytest.fixture()
def env(mcp, tmp_path, monkeypatch):
    monkeypatch.setenv("DESKLUX_CONFIG_PATH", str(tmp_path / "config.json"))
    monkeypatch.delenv("DESKLUX_MCP_TOKEN", raising=False)
    monkeypatch.delenv("DESKLUX_REQUIRE_TOKEN", raising=False)
    monkeypatch.setattr(mcp, "_LAST_GOOD_CONFIG", None, raising=False)
    return monkeypatch


def cfg_with(mcp, **overrides):
    cfg = mcp.ensure_valid_config({})
    cfg.update(overrides)
    return cfg


def bearer(token):
    return {"Authorization": f"Bearer {token}"}


def test_loopback_requires_token_by_default(mcp, env):
    cfg = cfg_with(mcp, agentRemoteToken=TOKEN)
    assert mcp.token_auth_required(cfg)
    for ip in ("127.0.0.1", "::1"):
        assert mcp._authorize(ip, {}, cfg) == (False, False)
    assert mcp._authorize("127.0.0.1", bearer("wrong-token"), cfg) == (False, False)
    assert mcp._authorize("127.0.0.1", bearer(TOKEN), cfg) == (True, True)
    assert mcp._authorize("127.0.0.1", {"X-DeskLux-Token": TOKEN}, cfg) == (True, True)


def test_required_auth_without_token_fails_closed(mcp, env):
    cfg = cfg_with(mcp, agentRemoteToken="")
    assert mcp._authorize("127.0.0.1", {}, cfg) == (False, False)
    assert mcp._authorize("127.0.0.1", bearer(""), cfg) == (False, False)


def test_non_ascii_token_is_refused_not_crashing(mcp, env):
    cfg = cfg_with(mcp, agentRemoteToken=TOKEN)
    assert mcp._authorize("127.0.0.1", bearer("töken"), cfg) == (False, False)


def test_opt_out_restores_unauthenticated_loopback_only(mcp, env):
    cfg = cfg_with(mcp, agentRemoteToken=TOKEN, agentRequireAuth=False)
    assert mcp._authorize("127.0.0.1", {}, cfg) == (True, False)
    assert mcp._authorize("127.0.0.1", bearer("wrong-token"), cfg) == (False, False)
    assert mcp._authorize("192.0.2.10", {}, cfg) == (False, False)
    assert mcp._authorize("192.0.2.10", bearer(TOKEN), cfg) == (True, True)


def test_environment_overrides_config(mcp, env):
    env.setenv("DESKLUX_REQUIRE_TOKEN", "0")
    assert not mcp.token_auth_required(cfg_with(mcp))
    env.setenv("DESKLUX_REQUIRE_TOKEN", "1")
    assert mcp.token_auth_required(cfg_with(mcp, agentRequireAuth=False))


def test_non_boolean_require_auth_makes_config_invalid(mcp, env):
    with pytest.raises(ValueError):
        mcp.ensure_valid_config({"agentRequireAuth": "false"})


def test_token_generated_once_and_saved(mcp, env):
    token = mcp.ensure_api_token()
    assert len(token) >= 43
    assert mcp.load_config()["agentRemoteToken"] == token
    assert mcp.ensure_api_token() == token


def test_no_token_generated_on_opt_out(mcp, env):
    cfg = mcp.load_config()
    cfg["agentRequireAuth"] = False
    mcp.save_config(cfg)
    assert mcp.ensure_api_token() == ""
    assert mcp.load_config()["agentRemoteToken"] == ""


def test_http_client_configs_carry_token(mcp, env):
    token = mcp.ensure_api_token()
    http_cfg = json.loads(mcp.format_client_config("http"))["mcpServers"]["desklux"]
    assert http_cfg["headers"] == bearer(token)
    vs = json.loads(mcp.format_client_config("vscode"))["servers"]["desklux"]
    assert vs["type"] == "http" and vs["headers"] == bearer(token)
    stdio = json.loads(mcp.format_client_config("stdio"))["mcpServers"]["desklux"]
    assert "headers" not in stdio
