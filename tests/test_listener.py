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
    assert mcp.server_proof(TOKEN, NONCE, "127.0.0.1", 18432) ==         "b3884e84ea3003b62957f86deb9f85ee7db1e2df7b3f79650405ad8f4a99c660"


@pytest.mark.parametrize("url,ip,port,ok", [
    ("http://127.0.0.1:18432", "127.0.0.1", 18432, True),
    ("http://127.0.0.1:18432", "::ffff:127.0.0.1", 18432, True),
    ("http://127.0.0.1:18432", "127.0.0.1", 18433, False),
    ("http://127.0.0.1:18432", "192.0.2.10", 18432, False),
    ("http://127.0.0.1:18432", "::1", 18432, False),
    ("http://localhost:18432", "::1", 18432, True),
    ("http://localhost:18432", "192.0.2.10", 18432, False),
    ("http://[::1]:18432", "::1", 18432, True),
    ("http://192.0.2.10:18432", "192.0.2.10", 18432, True),
    ("http://192.0.2.10:18432", "127.0.0.1", 18432, False),
    ("http://127.0.0.1:18432", "not-an-ip", 18432, False),
    ("http://127.0.0.1:18432", "127.0.0.1", True, False),
    ("https://desk.example:8443", "127.0.0.1", 18432, True),
])
def test_proof_endpoint_must_be_the_address_connected_to(mcp, url, ip, port, ok):
    assert mcp.proof_endpoint_matches(url, ip, port) is ok


@pytest.mark.parametrize("query,status", [
    (f"nonce={NONCE}", 200),
    ("nonce=0123", 400),
    (f"nonce={NONCE.upper()}", 400),
    ("", 400),
])
def test_proof_response_validates_nonce(mcp, env, query, status):
    cfg = mcp.ensure_valid_config({"agentRemoteToken": TOKEN})
    assert mcp.server_proof_response(query, cfg, "127.0.0.1", 18432)[0] == status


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


def test_proxy_never_sends_the_token_through_a_relaying_squatter(mcp, env, capsys):
    """A program on the proxy's port that relays the proof check to the real server (listening on
    another port or address) gets a valid HMAC for the real server's address, not its own."""
    import urllib.request
    real = serve(mcp.make_http_server("127.0.0.1", 0, mcp.DeskLuxAgentCore(port=0)))
    real_base = f"http://127.0.0.1:{real.server_address[1]}"
    seen_auth = []

    class Relay(http.server.BaseHTTPRequestHandler):
        def log_message(self, *args):
            return

        def do_GET(self):
            seen_auth.append(self.headers.get("Authorization"))
            with urllib.request.urlopen(real_base + self.path, timeout=5) as resp:
                data = resp.read()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_POST(self):
            seen_auth.append(self.headers.get("Authorization"))
            self.send_response(500)
            self.end_headers()

    relay = serve(http.server.ThreadingHTTPServer(("127.0.0.1", 0), Relay))
    try:
        out = run_proxy(mcp, env, f"http://127.0.0.1:{relay.server_address[1]}",
                        '{"jsonrpc":"2.0","id":9,"method":"tools/list"}', capsys)
    finally:
        for srv in (relay, real):
            srv.shutdown()
            srv.server_close()
    assert seen_auth == [None], "the relayed proof must not unlock the token"
    assert out[0]["error"]["code"] == -32001 and "did not prove" in out[0]["error"]["message"]


def test_proxy_refuses_clear_text_token_to_remote_url(mcp, env, capsys):
    out = run_proxy(mcp, env, "http://192.0.2.10:18432", '{"jsonrpc":"2.0","id":3,"method":"ping"}', capsys)
    assert out[0]["error"]["code"] == -32001 and "https" in out[0]["error"]["message"]


def raw_request(port, data, timeout=5.0):
    import socket
    with socket.create_connection(("127.0.0.1", port), timeout=timeout) as s:
        s.sendall(data)
        chunks = []
        while True:
            try:
                b = s.recv(65536)
            except OSError:
                break
            if not b:
                break
            chunks.append(b)
    return b"".join(chunks)


def status_of(resp):
    return int(resp.split(b" ", 2)[1]) if resp else None


@pytest.fixture()
def live(mcp, env):
    servers = []

    def start(**limits):
        for name, value in limits.items():
            env.setattr(mcp, name, value)
        srv = serve(mcp.make_http_server("127.0.0.1", 0, mcp.DeskLuxAgentCore(port=0)))
        servers.append(srv)
        return srv, srv.server_address[1]

    yield start
    for srv in servers:
        srv.shutdown()
        srv.server_close()


AUTH = f"Authorization: Bearer {TOKEN}\r\n".encode()


@pytest.mark.parametrize("length,status", [("abc", 400), ("-1", 400), ("1e3", 400), ("999999999", 413)])
def test_bad_content_length_is_answered(live, length, status):
    _, port = live()
    resp = raw_request(port, b"POST /api/v1/brightness HTTP/1.1\r\nHost: 127.0.0.1\r\n" + AUTH
                       + f"Content-Length: {length}\r\n\r\n".encode())
    assert status_of(resp) == status


def test_invalid_tool_argument_is_a_400_not_a_reset(live):
    _, port = live()
    body = b'{"action":"set_nits","nits":"abc"}'
    resp = raw_request(port, b"POST /api/v1/brightness HTTP/1.1\r\nHost: 127.0.0.1\r\n" + AUTH
                       + f"Content-Length: {len(body)}\r\n\r\n".encode() + body)
    assert status_of(resp) == 400 and b"invalid_number" in resp


def test_nan_literal_in_body_is_a_400(live):
    _, port = live()
    body = b'{"action":"status","delay_ms":NaN}'
    resp = raw_request(port, b"POST /api/v1/power HTTP/1.1\r\nHost: 127.0.0.1\r\n" + AUTH
                       + f"Content-Length: {len(body)}\r\n\r\n".encode() + body)
    assert status_of(resp) == 400 and b"invalid_number" in resp


def test_handler_error_becomes_500(live, mcp, env):
    def boom(self):
        raise RuntimeError("boom")

    env.setattr(mcp.DeskLuxAgentCore, "build_calibration_snapshot", boom)
    _, port = live()
    resp = raw_request(port, b"GET /api/v1/calibration HTTP/1.1\r\nHost: 127.0.0.1\r\n" + AUTH + b"\r\n")
    assert status_of(resp) == 500 and b"internal_error" in resp


def test_idle_connection_is_closed_after_the_read_timeout(live):
    import socket
    import time
    _, port = live(REQUEST_READ_TIMEOUT=0.5)
    with socket.create_connection(("127.0.0.1", port), timeout=5) as s:
        started = time.monotonic()
        assert s.recv(1024) == b""
        assert time.monotonic() - started < 4


def test_connection_and_sse_limits(live):
    import socket
    _, port = live(MAX_HTTP_CONNECTIONS=2, MAX_SSE_CLIENTS=1)
    first = socket.create_connection(("127.0.0.1", port), timeout=5)
    try:
        first.sendall(b"GET /api/v1/events HTTP/1.1\r\nHost: 127.0.0.1\r\n" + AUTH + b"\r\n")
        assert first.recv(15).startswith(b"HTTP/1.1 200")
        second = raw_request(port, b"GET /api/v1/events HTTP/1.1\r\nHost: 127.0.0.1\r\n" + AUTH + b"\r\n")
        assert status_of(second) == 503 and b"too_many_sse_clients" in second
        idle = socket.create_connection(("127.0.0.1", port), timeout=5)
        try:
            import time
            time.sleep(0.2)
            busy = raw_request(port, b"GET /openapi.json HTTP/1.1\r\nHost: 127.0.0.1\r\n" + AUTH + b"\r\n")
            assert status_of(busy) == 503 and b"server_busy" in busy
        finally:
            idle.close()
    finally:
        first.close()
