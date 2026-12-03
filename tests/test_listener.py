"""Listener hardening of the Python HTTP server and the stdio proxy: the proxy sends the API token
only to a server that proves it holds it. Servers bind an ephemeral loopback port, never 18432."""
from __future__ import annotations

import http.server
import io
import json
import threading

import pytest

TOKEN = "test-api-token-0123456789abcdefghijklmnop"
NONCE = "0123456789abcdef" * 2


@pytest.fixture()
def env(mcp, tmp_path, monkeypatch):
    monkeypatch.setenv("DESKLUX_CONFIG_PATH", str(tmp_path / "config.json"))
    monkeypatch.setenv("DESKLUX_MCP_TOKEN", TOKEN)
    monkeypatch.delenv("DESKLUX_REQUIRE_TOKEN", raising=False)
    monkeypatch.delenv("DESKLUX_ALLOW_HTTP_TOKEN", raising=False)
    monkeypatch.setattr(mcp, "_LAST_GOOD_CONFIG", None, raising=False)
    return monkeypatch


def serve(srv):
    t = threading.Thread(target=srv.serve_forever, daemon=True)
    t.start()
    return srv


def run_proxy(mcp, env, base_url, line, capsys):
    env.delenv("DESKLUX_STANDALONE", raising=False)
    env.setenv("DESKLUX_URL", base_url)
    env.setattr(mcp.sys, "stdin", io.StringIO(line + "\n"))
    mcp.run_stdio_server()
    return [json.loads(x) for x in capsys.readouterr().out.splitlines() if x.strip()]


def test_proof_vector_is_shared_with_the_apps(mcp):
    # Same constant as ListenerTests.ProofMatchesTheSharedVector in DeskLuxWin.Tests.
    assert mcp.server_proof(TOKEN, NONCE) == "ad669499d1f102c508c265f6e28fd9c2787c49e2f75b0ab42f836f56f6715cc3"


@pytest.mark.parametrize("query,status", [
    (f"nonce={NONCE}", 200),
    ("nonce=0123", 400),
    (f"nonce={NONCE.upper()}", 400),
    ("", 400),
])
def test_proof_response_validates_nonce(mcp, env, query, status):
    cfg = mcp.ensure_valid_config({"agentRemoteToken": TOKEN})
    assert mcp.server_proof_response(query, cfg)[0] == status


@pytest.mark.parametrize("url,allowed", [
    ("http://127.0.0.1:18432", True),
    ("http://localhost:18432", True),
    ("http://[::1]:18432", True),
    ("https://desk.example:8443", True),
    ("http://192.0.2.10:18432", False),
    ("http://desk.example:18432", False),
])
def test_token_sent_in_clear_only_to_loopback(mcp, env, url, allowed):
    assert (mcp.token_transport_problem(url) is None) == allowed
    env.setenv("DESKLUX_ALLOW_HTTP_TOKEN", "1")
    assert mcp.token_transport_problem(url) is None


def test_second_server_cannot_bind_a_listening_port(mcp, env):
    first = mcp.make_http_server("127.0.0.1", 0, mcp.DeskLuxAgentCore(port=0))
    try:
        port = first.server_address[1]
        with pytest.raises(OSError):
            mcp.make_http_server("127.0.0.1", port, mcp.DeskLuxAgentCore(port=port)).server_close()
    finally:
        first.server_close()


def test_proxy_forwards_to_a_verified_server(mcp, env, capsys):
    srv = serve(mcp.make_http_server("127.0.0.1", 0, mcp.DeskLuxAgentCore(port=0)))
    try:
        out = run_proxy(mcp, env, f"http://127.0.0.1:{srv.server_address[1]}",
                        '{"jsonrpc":"2.0","id":7,"method":"tools/list"}', capsys)
    finally:
        srv.shutdown()
        srv.server_close()
    assert out[0]["id"] == 7 and len(out[0]["result"]["tools"]) == 10


def test_proxy_never_sends_the_token_to_an_impostor(mcp, env, capsys):
    seen_auth = []

    class Impostor(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            return

        def _reply(self, body):
            data = json.dumps(body).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):
            seen_auth.append(self.headers.get("Authorization"))
            self._reply({"ok": True, "proof": "0" * 64})

        def do_POST(self):
            seen_auth.append(self.headers.get("Authorization"))
            self._reply({"jsonrpc": "2.0", "id": 7, "result": {"tools": []}})

    srv = serve(http.server.ThreadingHTTPServer(("127.0.0.1", 0), Impostor))
    try:
        out = run_proxy(mcp, env, f"http://127.0.0.1:{srv.server_address[1]}",
                        '{"jsonrpc":"2.0","id":7,"method":"tools/list"}', capsys)
    finally:
        srv.shutdown()
        srv.server_close()
    assert seen_auth == [None], "only the unauthenticated proof request may reach the impostor"
    assert out == [{"jsonrpc": "2.0", "id": 7, "error": {"code": -32001, "message": out[0]["error"]["message"]}}]
    assert "did not prove" in out[0]["error"]["message"]


def test_proxy_refuses_clear_text_token_to_remote_url(mcp, env, capsys):
    out = run_proxy(mcp, env, "http://192.0.2.10:18432", '{"jsonrpc":"2.0","id":3,"method":"ping"}', capsys)
    assert out[0]["error"]["code"] == -32001 and "https" in out[0]["error"]["message"]
