"""config.json holds the API tokens: API output redacts secrets at any depth and URL credentials,
and on POSIX the file and its copies are owner-only (0600)."""
from __future__ import annotations

import json
import os
import stat

import pytest

OWNER = "placeholder-owner-token-0123456789abcdef"
NESTED = "placeholder-nested-secret"
URL_PASSWORD = "placeholder-url-password"

posix_only = pytest.mark.skipif(os.name != "posix", reason="file modes are POSIX-only; Windows relies on the profile ACL")


def test_secrets_at_any_depth_and_url_userinfo_are_redacted(mcp):
    cfg = mcp.ensure_valid_config({
        "agentRemoteToken": OWNER,
        "peers": [{"name": "mac", "os": "macos", "enabled": True,
                   "url": f"https://user:{URL_PASSWORD}@mac.example.ts.net:8443/path", "apiToken": NESTED}],
        "peerUrl": "https://only-user@win.example.ts.net:8443",
        "integrations": {"hue": {"clientSecret": NESTED, "host": "hue.example"}},
        "displays": {"swift": {"vendorPassword": NESTED}},
        "emptyToken": "",
    })
    out = mcp.sanitize_config(cfg)
    text = json.dumps(out)
    for secret in (OWNER, NESTED, URL_PASSWORD, "only-user"):
        assert secret not in text
    assert out["peers"][0]["url"] == "https://***REDACTED***@mac.example.ts.net:8443/path"
    assert out["peers"][0]["apiToken"] == "***REDACTED***" and out["peers"][0]["name"] == "mac"
    assert out["peerUrl"] == "https://***REDACTED***@win.example.ts.net:8443"
    assert out["integrations"]["hue"] == {"clientSecret": "***REDACTED***", "host": "hue.example"}
    assert out["displays"]["swift"]["vendorPassword"] == "***REDACTED***"
    assert out["emptyToken"] == ""
    assert cfg["agentRemoteToken"] == OWNER, "sanitize_config must not modify its input"


@pytest.mark.parametrize("value,expected", [
    ("https://host.example:8443", "https://host.example:8443"),
    ("https://a:b@host.example/x@y", "https://***REDACTED***@host.example/x@y"),
    ("ssh://a@b@host.example", "ssh://***REDACTED***@host.example"),
    ("not a url user@host", "not a url user@host"),
    ("mailto:user@example.com", "mailto:user@example.com"),
])
def test_url_userinfo(mcp, value, expected):
    assert mcp.sanitize_config({"u": value})["u"] == expected


def _mode(path) -> int:
    return stat.S_IMODE(os.stat(path).st_mode)


@posix_only
def test_saved_config_and_backup_are_owner_only(mcp):
    path = mcp.get_config_path()
    cfg = mcp.load_config()
    mcp.save_config(cfg)
    mcp.save_config(cfg)
    assert _mode(path) == 0o600
    assert _mode(path.parent / (path.name + ".bak")) == 0o600


@posix_only
def test_load_tightens_a_world_readable_config(mcp):
    path = mcp.get_config_path()
    mcp.save_config(mcp.load_config())
    os.chmod(path, 0o644)
    mcp.load_config()
    assert _mode(path) == 0o600


@posix_only
def test_desk_brightness_cli_writes_owner_only(mac_desk_brightness, tmp_path, monkeypatch):
    target = tmp_path / "cli" / "config.json"
    monkeypatch.setattr(mac_desk_brightness, "CFG_PATH", target)
    monkeypatch.setattr(mac_desk_brightness, "_CONFIG_ERROR", None)
    assert mac_desk_brightness.save_config({"targetNits": 120})
    assert mac_desk_brightness.save_config({"targetNits": 130})
    assert _mode(target) == 0o600 and _mode(target.parent / "config.json.bak") == 0o600
    assert _mode(target.parent) == 0o700


def test_private_writer_round_trips(mcp, tmp_path):
    target = tmp_path / "private.json"
    mcp._write_private_bytes(target, b'{"a": 1}')
    mcp._write_private_bytes(target, b'{"b": 2}')
    assert target.read_bytes() == b'{"b": 2}'
