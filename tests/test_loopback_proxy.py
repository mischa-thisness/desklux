"""Loopback requests never go through HTTP_PROXY or the system proxy.

urllib's default opener exempts only hosts listed in no_proxy, so with a proxy configured the
BetterDisplay calls and the stdio proxy's token-bearing request to 127.0.0.1 would go to it.
"""
from __future__ import annotations

import http.server
import threading
import urllib.request

import pytest

from conftest import REPO_ROOT

DEAD_PROXY = "http://127.0.0.1:9"  # discard port: any request routed here fails


def _proxy_handlers(opener):
    # ProxyHandler({}) registers no protocol methods, so build_opener drops it entirely; what
    # matters is that the default (environment / system) ProxyHandler is not installed either.
    return [h for h in opener.handlers if isinstance(h, urllib.request.ProxyHandler) and h.proxies]


@pytest.fixture
def proxy_env(monkeypatch):
    for name in ("NO_PROXY", "no_proxy"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("HTTP_PROXY", DEAD_PROXY)
    monkeypatch.setenv("http_proxy", DEAD_PROXY)


@pytest.mark.parametrize("url", [
    "http://127.0.0.1:55777/get?name=Retina&brightness",
    "http://localhost:18432/mcp",
    "http://[::1]:18432/mcp",
])
def test_local_opener_has_no_proxy_for_loopback(mcp, proxy_env, url):
    assert _proxy_handlers(mcp.local_opener(url)) == []


def test_local_opener_keeps_proxy_settings_for_remote_hosts(mcp, proxy_env):
    handlers = _proxy_handlers(mcp.local_opener("https://desk.example.test:18432/mcp"))
    assert handlers


def test_local_opener_never_follows_redirects(mcp):
    opener = mcp.local_opener("http://127.0.0.1:55777/")
    assert any(isinstance(h, mcp._NoRedirect) for h in opener.handlers)


def test_loopback_request_bypasses_configured_proxy(mcp, proxy_env):
    class Handler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):  # noqa: N802
            body = b"ok"
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *args):
            pass

    server = http.server.HTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        url = f"http://127.0.0.1:{server.server_address[1]}/ping"
        with mcp.local_opener(url).open(url, timeout=5) as resp:
            assert resp.read() == b"ok"
    finally:
        server.shutdown()
        server.server_close()


def test_desk_brightness_opener_has_no_proxy(mac_desk_brightness):
    assert _proxy_handlers(mac_desk_brightness._BD_OPENER) == []


@pytest.mark.parametrize("relpath", ["mcp/desklux_mcp.py", "macos/cli/desk-brightness"])
def test_no_default_urlopen(relpath):
    src = (REPO_ROOT / relpath).read_text(encoding="utf-8")
    assert "urllib.request.urlopen(" not in src
