#!/usr/bin/env python3
"""
desk-off — Turn off all desk displays (macOS peer XDR, external OLED, Windows OLED)
from Windows, with optional --keep-awake (holds native OS system-awake assertions
on both machines while displays sleep) and optional Sonos Beam mute.

Execution order prevents external monitor Auto-Input-Switch wake races:
  1. Immediately (in parallel):
     - Optionally mute Sonos Beam over local UPnP/SOAP (:1400) if configured
     - Sleep macOS peer displays via Tailscale Peer Mesh (:8443/v1/exec -> DeskLux.app's desk-off --no-legion --no-mute [--keep-awake])
       (fast-skips if Tailscale reports peer is offline/asleep)
  2. Immediately after the macOS peer finishes (or skips/times out):
     - Turn off local Windows display(s) via display-off.exe [--keep-awake] [--now|--delay] [--lock]
     --lock locks only this Windows workstation; the macOS peer cannot be locked and is reported
     as "lock_unsupported_on_macos" in the JSON "lock" object.
"""
from __future__ import annotations

import argparse
import concurrent.futures
import http.client
import ipaddress
import json
import os
import re
import shlex
import socket
import ssl
import stat
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import datetime
from pathlib import Path
from typing import Any

HOME = Path.home()
DESKLUX_CFG = Path(os.environ.get("DESKLUX_CONFIG_PATH") or (HOME / ".config" / "desk-brightness" / "config.json"))
SONOS_CFG = HOME / ".config" / "sonos-beam" / "config.json"
MESH_PEERS = HOME / ".config" / "antigravity-mesh" / "peers.json"
MESH_TOKEN = HOME / ".config" / "antigravity-mesh" / "token"
SCRIPT_DIR = Path(__file__).resolve().parent


def find_display_off_exe(script_dir: Path = SCRIPT_DIR, home: Path = HOME) -> Path:
    """display-off.exe ships next to this script (windows/install.ps1 copies both into the
    install folder; build.ps1 stages both in the publish folder). The hand-copied ~/.local/bin
    location of older installs is still honoured. Returns the preferred path when none exists."""
    candidates = [
        script_dir / "display-off.exe",
        script_dir.parent / "DeskLuxWin" / "publish" / "display-off.exe",
        home / ".local" / "bin" / "display-off.exe",
    ]
    for candidate in candidates:
        if candidate.is_file():
            return candidate
    return candidates[0]


DISPLAY_OFF_EXE = find_display_off_exe()
TAILSCALE_EXE = Path(r"C:\Program Files\Tailscale\tailscale.exe")
LOG_FILE = Path(os.environ.get("TEMP", str(HOME))) / "desk-off.log"

LOG_MAX_BYTES = 256 * 1024
# Full results (peer names, addresses, Sonos room, remote output) are logged only on request.
LOG_VERBOSE = os.environ.get("DESKLUX_LOG_VERBOSE") == "1"
_LOG_CODE_RE = re.compile(r"^[a-z0-9_]{1,40}$")


def rotate_log(path: Path) -> None:
    """Moves the log to <name>.1 once it passes LOG_MAX_BYTES, so it never grows without bound."""
    try:
        st = os.lstat(path)
    except OSError:
        return
    if stat.S_ISREG(st.st_mode) and st.st_size > LOG_MAX_BYTES:
        try:
            os.replace(path, path.with_name(path.name + ".1"))
        except OSError:
            pass


def log_summary(results: dict[str, Any]) -> str:
    """One log line with the outcome of each part only; identifiers and remote output stay out."""
    if LOG_VERBOSE:
        return json.dumps(results)
    parts = [f"ok={bool(results.get('ok'))}", f"keep_awake={bool(results.get('keep_awake'))}"]
    for key, val in results.items():
        if not isinstance(val, dict):
            continue
        if key == "lock":
            codes = [f"{k}:{v}" for k, v in val.items() if isinstance(v, str) and _LOG_CODE_RE.match(v)]
            parts.append("lock=" + ",".join(codes))
            continue
        state = "skipped" if val.get("skipped") else ("ok" if val.get("ok") else "failed")
        err = val.get("error")
        if state == "failed" and isinstance(err, str) and _LOG_CODE_RE.match(err):
            state += f"({err})"
        parts.append(f"{key}={state}")
    return " ".join(parts)


# On the Mac peer, macos/install.sh puts desk-off inside DeskLux.app and links it from
# ~/.local/bin, which is also where older hand-made installs keep it.
MAC_DESK_OFF = (
    'D=/Applications/DeskLux.app/Contents/Resources/bin/desk-off; '
    '[ -x "$D" ] || D="$HOME/.local/bin/desk-off"; "$D"'
)
MAC_DESK_OFF_FLAGS = "--no-legion --no-mute --delay 250 --json"
MAC_DESK_OFF_BASE = f"{MAC_DESK_OFF} {MAC_DESK_OFF_FLAGS}"
MAC_DESK_WAKE_FLAGS = "--wake --no-legion --json"
# The Mac's desk-off cannot lock the macOS session, so --lock is never sent to the peer; the
# result's "lock" object says per host what happened instead of implying the Mac was locked.
PEER_LOCK_UNSUPPORTED = "lock_unsupported_on_macos"

# ── Peer command construction ────────────────────────────────────────────────────
# The mesh /v1/exec endpoint runs any bash string for whoever holds the mesh token, so the
# command line is built in one place: every argument must look like a flag or a number and is
# shell-quoted (shlex.quote), and the finished command may not contain control characters.
# Interim hardening until peers talk to each other's DeskLux API (see SECURITY.md).
_MAC_ARG_RE = re.compile(r"^(--[a-z][a-z0-9-]*|[0-9]+)$")
_CONTROL_RE = re.compile(r"[\x00-\x1f\x7f]")


def mac_desk_off_command(args: list[str]) -> str:
    """bash command line that runs the Mac's desk-off with args; raises ValueError on a bad arg."""
    for arg in args:
        if not isinstance(arg, str) or not _MAC_ARG_RE.match(arg):
            raise ValueError(f"invalid desk-off argument for the macOS peer: {arg!r}")
    cmd = " ".join([MAC_DESK_OFF, *(shlex.quote(a) for a in args)])
    if _CONTROL_RE.search(cmd):
        raise ValueError("control characters are not allowed in peer commands")
    return cmd


def log(msg: str) -> None:
    ts = datetime.now().strftime("%Y-%m-%d %H:%M:%S.%f")[:-3]
    rotate_log(LOG_FILE)
    try:
        with LOG_FILE.open("a", encoding="utf-8") as fh:
            fh.write(f"[{ts}] {msg}\n")
    except OSError:
        pass


def load_json(path: Path) -> dict[str, Any]:
    try:
        return json.loads(path.read_text(encoding="utf-8-sig"))
    except Exception:
        return {}


def resolve_local_name() -> str:
    env_name = os.environ.get("DESKLUX_LOCAL_NAME", "").strip()
    if env_name:
        return env_name
    cfg = load_json(DESKLUX_CFG)
    for entry in cfg.get("peers") or []:
        if isinstance(entry, dict) and entry.get("enabled", True) and str(entry.get("os", "")).lower() == "windows":
            if entry.get("name"):
                return str(entry["name"]).strip()
    if cfg.get("localName"):
        return str(cfg["localName"]).strip()
    mesh = load_json(MESH_PEERS)
    if mesh.get("self"):
        return str(mesh["self"]).strip()
    return socket.gethostname().lower()


# ── Mesh token origin binding ────────────────────────────────────────────────────
# The mesh token authorises remote command execution on the peer, while peer URLs in
# config.json can be changed through the agent API. The token is therefore only sent
# to https origins listed where that API cannot write: DESKLUX_PEER_URL,
# DESKLUX_MESH_TRUSTED_ORIGINS, the mesh's own peers.json, or
# desklux-trusted-origins.txt next to the token file.
MESH_TRUSTED_ORIGINS = MESH_TOKEN.parent / "desklux-trusted-origins.txt"


def https_origin(url: Any) -> str:
    """Normalised 'https://host:port' of a URL, or '' when it is not a plain https URL."""
    try:
        parts = urllib.parse.urlsplit(str(url or "").strip())
        port = parts.port
    except ValueError:
        return ""
    if parts.scheme.lower() != "https" or not parts.hostname:
        return ""
    if parts.username is not None or parts.password is not None:
        return ""
    return f"https://{parts.hostname.lower().rstrip('.')}:{port or 443}"


def mesh_trusted_origins() -> set[str]:
    candidates = [os.environ.get("DESKLUX_PEER_URL", "")]
    candidates += os.environ.get("DESKLUX_MESH_TRUSTED_ORIGINS", "").replace(",", " ").split()
    try:
        peers = json.loads(MESH_PEERS.read_text(encoding="utf-8-sig")).get("peers")
    except Exception:
        peers = None
    if isinstance(peers, dict):
        for info in peers.values():
            if isinstance(info, dict) and isinstance(info.get("url"), str):
                candidates.append(info["url"])
    try:
        for line in MESH_TRUSTED_ORIGINS.read_text(encoding="utf-8-sig").splitlines():
            line = line.split("#", 1)[0].strip()
            if line:
                candidates.append(line)
    except Exception:
        pass
    return {o for o in (https_origin(c) for c in candidates) if o}


def read_mesh_token(url: str) -> str:
    """Return the mesh token for a request to url; raise if url is not a trusted https origin."""
    origin = https_origin(url)
    if not origin or origin not in mesh_trusted_origins():
        raise PermissionError(
            "peer URL origin is not trusted for the mesh token; add it to "
            "~/.config/antigravity-mesh/desklux-trusted-origins.txt (see SECURITY.md)"
        )
    return os.environ.get("DESKLUX_MESH_TOKEN", "").strip() or MESH_TOKEN.read_text(encoding="utf-8").strip()


class _NoRedirect(urllib.request.HTTPRedirectHandler):
    """Peer requests never follow redirects, so the token cannot be replayed to another host."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def open_peer(req: urllib.request.Request, timeout: float):
    tls = ssl.create_default_context()
    return urllib.request.build_opener(urllib.request.HTTPSHandler(context=tls), _NoRedirect()).open(req, timeout=timeout)


def resolve_mac_peer() -> tuple[str, str]:
    env_url = os.environ.get("DESKLUX_PEER_URL", "").strip().rstrip("/")
    env_name = os.environ.get("DESKLUX_PEER_NAME", "").strip()
    if env_url:
        return (env_name or "mac-peer", env_url)

    cfg = load_json(DESKLUX_CFG)
    for entry in cfg.get("peers") or []:
        if not isinstance(entry, dict) or not entry.get("enabled", True):
            continue
        if str(entry.get("os", "")).lower() in ("macos", "darwin") and entry.get("url"):
            return (str(entry.get("name") or "mac-peer").strip(), str(entry["url"]).strip().rstrip("/"))

    if cfg.get("peerUrl"):
        return (str(cfg.get("peerName") or "mac-peer").strip(), str(cfg["peerUrl"]).strip().rstrip("/"))

    mesh = load_json(MESH_PEERS)
    self_name = str(mesh.get("self") or "").lower()
    peers = mesh.get("peers") or {}
    preferred = str(cfg.get("peerName") or "").strip()
    if preferred and isinstance(peers.get(preferred), dict) and peers[preferred].get("url"):
        return (preferred, str(peers[preferred]["url"]).strip().rstrip("/"))
    for name, info in peers.items():
        if name.lower() == self_name or not isinstance(info, dict):
            continue
        if str(info.get("os", "")).lower() in ("darwin", "macos") and info.get("url"):
            return (name, str(info["url"]).strip().rstrip("/"))

    return (preferred or "mac-peer", "")


def resolve_sonos_target() -> tuple[str, str]:
    desklux_cfg = load_json(DESKLUX_CFG)
    sonos_cfg = load_json(SONOS_CFG)
    ip = (
        os.environ.get("DESKLUX_SONOS_IP", "").strip()
        or str(desklux_cfg.get("sonosIp") or desklux_cfg.get("sonos_ip") or "").strip()
        or str(sonos_cfg.get("beam_ip") or "").strip()
    )
    room = str(sonos_cfg.get("beam_room") or "beam").strip()
    return ip, room


# The Sonos target must be an IPv4 literal on a private LAN or link-local network (10/8, 172.16/12,
# 192.168/16, 169.254/16): config.json can be written through the agent API, and a free-form value
# could otherwise point the SOAP request at loopback services or change host, port and path.
SONOS_ALLOWED_NETWORKS = tuple(
    ipaddress.IPv4Network(n) for n in ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16")
)


def parse_sonos_ip(value: str) -> str | None:
    """The canonical address when value is an allowed Sonos IPv4 literal, else None."""
    try:
        addr = ipaddress.IPv4Address(value.strip())
    except ValueError:
        return None
    return str(addr) if any(addr in net for net in SONOS_ALLOWED_NETWORKS) else None


def mute_sonos_beam(dry_run: bool = False) -> dict[str, Any]:
    raw_ip, room = resolve_sonos_target()
    if not raw_ip:
        return {"ok": True, "skipped": True, "reason": "sonos_ip not configured"}
    ip = parse_sonos_ip(raw_ip)
    if ip is None:
        return {"ok": True, "skipped": True, "reason": "sonos_ip_invalid: must be an IPv4 address in 10/8, 172.16/12, 192.168/16 or 169.254/16"}
    if dry_run:
        return {"ok": True, "dry_run": True, "ip": ip, "room": room, "action": "would SetMute=1"}

    payload = (
        '<?xml version="1.0" encoding="utf-8"?>'
        '<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" '
        's:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/">'
        '<s:Body><u:SetMute xmlns:u="urn:schemas-upnp-org:service:RenderingControl:1">'
        "<InstanceID>0</InstanceID><Channel>Master</Channel><DesiredMute>1</DesiredMute>"
        "</u:SetMute></s:Body></s:Envelope>"
    ).encode("utf-8")

    t0 = time.monotonic()
    try:
        conn = http.client.HTTPConnection(ip, 1400, timeout=1.5)
        try:
            conn.request(
                "POST",
                "/MediaRenderer/RenderingControl/Control",
                body=payload,
                headers={
                    "Content-Type": 'text/xml; charset="utf-8"',
                    "SOAPACTION": '"urn:schemas-upnp-org:service:RenderingControl:1#SetMute"',
                },
            )
            resp = conn.getresponse()
            resp.read()
            ok = 200 <= resp.status < 300
            err = "" if ok else f"HTTP {resp.status}"
        finally:
            conn.close()
    except Exception as exc:
        ok = False
        err = str(exc)

    return {"ok": ok, "ip": ip, "room": room, "duration_ms": int((time.monotonic() - t0) * 1000), "error": err}


def check_mac_tailscale_online(peer_name: str, peer_url: str) -> bool | None:
    if not TAILSCALE_EXE.exists():
        return None
    needles = {peer_name.lower()} if peer_name else set()
    if peer_url:
        host_part = (urllib.parse.urlparse(peer_url).hostname or "").lower()
        if host_part:
            needles.add(host_part)
            needles.add(host_part.split(".")[0])
    needles.discard("")
    if not needles:
        return None
    try:
        res = subprocess.run(
            [str(TAILSCALE_EXE), "status", "--json"],
            capture_output=True,
            text=True,
            timeout=1.5,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        if res.returncode != 0 or not res.stdout:
            return None
        data = json.loads(res.stdout)
        for peer in (data.get("Peer") or {}).values():
            host = (peer.get("HostName") or "").lower()
            dns = (peer.get("DNSName") or "").lower().rstrip(".")
            if any(n and (n == host or n in dns) for n in needles):
                return bool(peer.get("Online", False))
    except Exception:
        return None
    return None


def _exec_on_mac(cmd: str, timeout: float = 3.5) -> dict[str, Any]:
    t0 = time.monotonic()
    peer_name, peer_url = resolve_mac_peer()
    if not peer_url:
        return {"ok": True, "skipped": True, "peer": peer_name, "reason": f"{peer_name} not configured"}

    online = check_mac_tailscale_online(peer_name, peer_url)
    if online is False:
        return {
            "ok": True,
            "skipped": True,
            "peer": peer_name,
            "reason": f"{peer_name} is offline/asleep on Tailscale",
            "duration_ms": int((time.monotonic() - t0) * 1000),
        }

    try:
        token = read_mesh_token(peer_url.rstrip("/") + "/v1/exec")
    except Exception as exc:
        return {"ok": False, "peer": peer_name, "error": f"unable to read peer mesh token: {exc}"}

    url = peer_url.rstrip("/") + "/v1/exec"
    payload = json.dumps({"command": cmd, "shell": "bash", "timeout": 8}).encode("utf-8")
    req = urllib.request.Request(
        url,
        data=payload,
        headers={
            "Authorization": f"Bearer {token}",
            "Content-Type": "application/json; charset=utf-8",
            "Accept": "application/json",
        },
        method="POST",
    )

    try:
        with open_peer(req, timeout) as resp:
            body = json.loads(resp.read().decode("utf-8", errors="replace"))
        return {
            "ok": bool(body.get("ok")),
            "peer": peer_name,
            "returncode": body.get("returncode"),
            "duration_ms": int((time.monotonic() - t0) * 1000),
            "remote_stdout": (body.get("stdout") or "").strip()[:400],
            # The peer's stderr is not passed on (it reaches agents as tool output); a fixed code is.
            "stderr": "" if body.get("ok") else "peer_exec_failed",
        }
    except (urllib.error.URLError, socket.timeout, TimeoutError) as exc:
        return {"ok": False, "peer": peer_name, "reachable": False, "duration_ms": int((time.monotonic() - t0) * 1000), "error": str(exc)}
    except Exception as exc:
        return {"ok": False, "peer": peer_name, "duration_ms": int((time.monotonic() - t0) * 1000), "error": str(exc)}


def sleep_mac_displays(dry_run: bool = False, timeout: float = 3.5, keep_awake: bool = False) -> dict[str, Any]:
    args = shlex.split(MAC_DESK_OFF_FLAGS) + (["--keep-awake"] if keep_awake else []) + (["--dry-run"] if dry_run else [])
    res = _exec_on_mac(mac_desk_off_command(args), timeout=timeout)
    res["dry_run"] = dry_run
    res["keep_awake"] = keep_awake
    return res


def wake_mac_displays(timeout: float = 3.5) -> dict[str, Any]:
    return _exec_on_mac(mac_desk_off_command(shlex.split(MAC_DESK_WAKE_FLAGS)), timeout=timeout)


def sleep_legion_displays(
    delay_ms: int = 250,
    lock: bool = False,
    dry_run: bool = False,
    keep_awake: bool = False,
) -> dict[str, Any]:
    if not DISPLAY_OFF_EXE.exists():
        return {"ok": False, "error": f"missing {DISPLAY_OFF_EXE}"}
    args = [str(DISPLAY_OFF_EXE)]
    if keep_awake:
        args.append("--keep-awake")
    if lock:
        args.append("--lock")
    if delay_ms > 0:
        args.extend(["--delay", str(delay_ms)])
    else:
        args.append("--now")
    if dry_run:
        args.append("--dry-run")
        res = subprocess.run(
            args,
            capture_output=True,
            text=True,
            timeout=5.0,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        return {
            "ok": res.returncode == 0,
            "dry_run": True,
            "keep_awake": keep_awake,
            "command": " ".join(args),
            "stdout": (res.stdout or "").strip(),
        }

    if keep_awake:
        # --keep-awake launches a detached resident guard and exits cleanly once armed
        res = subprocess.run(
            args,
            capture_output=True,
            text=True,
            timeout=8.0,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        return {
            "ok": res.returncode == 0,
            "keep_awake": True,
            "lock": lock,
            "delay_ms": delay_ms,
            "stdout": (res.stdout or "").strip(),
        }

    proc = subprocess.Popen(
        args,
        stdin=subprocess.DEVNULL,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0) | getattr(subprocess, "DETACHED_PROCESS", 0),
    )
    return {"ok": True, "pid": proc.pid, "keep_awake": False, "lock": lock, "delay_ms": delay_ms}


def wake_legion_local() -> dict[str, Any]:
    if not DISPLAY_OFF_EXE.exists():
        return {"ok": False, "error": f"missing {DISPLAY_OFF_EXE}"}
    res = subprocess.run(
        [str(DISPLAY_OFF_EXE), "--wake"],
        capture_output=True,
        text=True,
        timeout=4.0,
        creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    return {"ok": res.returncode == 0, "stdout": (res.stdout or "").strip()}


def cmd_status() -> dict[str, Any]:
    sonos_ip, sonos_room = resolve_sonos_target()
    peer_name, peer_url = resolve_mac_peer()
    guard_status: dict[str, Any] = {}
    if DISPLAY_OFF_EXE.exists():
        try:
            res = subprocess.run(
                [str(DISPLAY_OFF_EXE), "--status"],
                capture_output=True,
                text=True,
                timeout=3.0,
                creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
            )
            if res.returncode == 0 and res.stdout.strip():
                guard_status = json.loads(res.stdout.strip())
        except Exception:
            pass
    return {
        "host": resolve_local_name(),
        "peer": peer_name,
        "display_off_exe": str(DISPLAY_OFF_EXE),
        "display_off_exists": DISPLAY_OFF_EXE.exists(),
        "local_guard": guard_status,
        "peer_tailscale_online": check_mac_tailscale_online(peer_name, peer_url),
        "sonos_beam": {"ip": sonos_ip or None, "room": sonos_room},
    }


def build_parser() -> argparse.ArgumentParser:
    """The command-line contract. Callers (DeskLuxWin, mcp/desklux_mcp.py) are tested against it."""
    ap = argparse.ArgumentParser(
        description="Turn off all desk displays (macOS peer, external OLED, Windows OLED) with optional keep-awake & Sonos mute."
    )
    ap.add_argument("--dry-run", action="store_true", help="Verify every step without turning off displays or muting")
    ap.add_argument("--status", action="store_true", help="Print JSON status of local tool, peer host, and Sonos")
    ap.add_argument("--wake", action="store_true", help="Release keep-awake guards and wake all mesh displays")
    ap.add_argument("--keep-awake", action="store_true", help="Hold OS system-awake assertions on both machines while displays stay off")
    ap.add_argument("--displays-only", action="store_true", help="Turn off all displays while keeping machines awake and audio unmuted")
    ap.add_argument("--lock", action="store_true", help="Also lock the Windows workstation before powering displays off (the macOS peer is not locked; see the JSON 'lock' field)")
    ap.add_argument("--no-mute", action="store_true", help="Skip muting Sonos Beam")
    ap.add_argument("--no-mac", "--no-peer", dest="no_mac", action="store_true", help="Skip turning off macOS peer displays")
    ap.add_argument("--no-legion", "--no-local", dest="no_legion", action="store_true", help="Skip turning off local Windows displays")
    ap.add_argument("--delay", type=int, default=250, help="Delay (ms) before Windows display-off (default: 250)")
    ap.add_argument("--mac-timeout", "--peer-timeout", dest="mac_timeout", type=float, default=3.5, help="HTTP timeout (s) for macOS peer exec")
    ap.add_argument("--json", action="store_true", help="Emit JSON summary")
    return ap


def main() -> int:
    args = build_parser().parse_args()

    if args.displays_only:
        args.no_mute = True
        args.keep_awake = True

    if args.status:
        print(json.dumps(cmd_status(), indent=2))
        return 0

    if args.wake:
        out: dict[str, Any] = {}
        with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
            f_leg = pool.submit(wake_legion_local) if not args.no_legion else None
            f_mac = pool.submit(wake_mac_displays, args.mac_timeout) if not args.no_mac else None
            if f_leg is not None:
                out["local"] = f_leg.result()
            if f_mac is not None:
                out["peer"] = f_mac.result()
        if "local" in out:
            out["ok"] = bool(out["local"].get("ok"))
        elif "peer" in out:
            # Peer-only wake (--no-local): the result is the peer's.
            out["ok"] = bool(out["peer"].get("ok") or out["peer"].get("skipped"))
        else:
            out["ok"] = True
        if args.json:
            print(json.dumps(out, indent=2))
        else:
            print("Mesh displays woken." if out["ok"] else f"Wake error: {json.dumps(out)}")
        return 0 if out["ok"] else 1

    if args.lock and args.no_legion and not args.no_mac:
        # Only the Mac would be touched and it cannot be locked: refuse before doing anything.
        err = {"ok": False, "error": PEER_LOCK_UNSUPPORTED, "lock": {"local": "not_run", "peer": PEER_LOCK_UNSUPPORTED}}
        if args.json:
            print(json.dumps(err, indent=2))
        else:
            print("desk-off: --lock cannot lock the macOS peer; run without --lock or include the local host.", file=sys.stderr)
        return 2

    t0 = time.monotonic()
    log(
        f"desk-off invoked (dry_run={args.dry_run}, keep_awake={args.keep_awake}, "
        f"lock={args.lock}, no_mute={args.no_mute}, no_mac={args.no_mac})"
    )
    results: dict[str, Any] = {"keep_awake": bool(args.keep_awake)}

    # Phase 1: Mute Sonos Beam (unless skipped) + sleep macOS peer displays in parallel BEFORE turning off local displays
    # so external OLED Auto-Input-Switch doesn't race back onto the peer.
    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
        futs: dict[str, concurrent.futures.Future[dict[str, Any]]] = {}
        if not args.no_mute:
            futs["sonos_beam"] = pool.submit(mute_sonos_beam, args.dry_run)
        if not args.no_mac:
            futs["peer"] = pool.submit(sleep_mac_displays, args.dry_run, args.mac_timeout, args.keep_awake)
        for key, fut in futs.items():
            try:
                results[key] = fut.result()
            except Exception as exc:
                results[key] = {"ok": False, "error": str(exc)}

    # Phase 2: Turn off local Windows displays
    if not args.no_legion:
        results["local"] = sleep_legion_displays(
            delay_ms=max(0, args.delay),
            lock=args.lock,
            dry_run=args.dry_run,
            keep_awake=args.keep_awake,
        )

    if args.dry_run:
        overall_ok = all(
            bool(results[k].get("ok") or results[k].get("skipped"))
            for k in ("local", "peer", "sonos_beam")
            if k in results
        )
    elif not args.no_legion:
        overall_ok = bool(results.get("local", {}).get("ok"))
    elif not args.no_mac:
        pr = results.get("peer", {})
        overall_ok = bool(pr.get("ok") or pr.get("skipped"))
    else:
        overall_ok = True

    if args.lock:
        if args.no_legion:
            local_lock = "not_run"
        elif not results.get("local", {}).get("ok"):
            local_lock = "failed"
        else:
            local_lock = "dry_run" if args.dry_run else "requested"
        results["lock"] = {"local": local_lock, "peer": "not_run" if args.no_mac else PEER_LOCK_UNSUPPORTED}

    results["ok"] = overall_ok
    results["total_ms"] = int((time.monotonic() - t0) * 1000)
    log(f"desk-off finished in {results['total_ms']}ms: {log_summary(results)}")

    if args.json:
        print(json.dumps(results, indent=2))
    else:
        parts = []
        if "sonos_beam" in results:
            sb = results["sonos_beam"]
            if sb.get("skipped"):
                parts.append("Sonos: skipped")
            else:
                parts.append(f"Sonos({sb.get('room','beam')}): {'dry-run' if sb.get('dry_run') else ('muted' if sb.get('ok') else 'err')}")
        if "peer" in results:
            pr = results["peer"]
            pname = pr.get("peer", "peer")
            if pr.get("skipped"):
                parts.append(f"{pname}: offline/skipped")
            elif pr.get("dry_run"):
                parts.append(f"{pname}: dry-run ok" if pr.get("ok") else f"{pname}: dry-run err")
            else:
                parts.append(f"{pname}: off (awake)" if (pr.get("ok") and args.keep_awake) else (f"{pname}: off" if pr.get("ok") else f"{pname}: unreachable"))
        if "local" in results:
            lc = results["local"]
            if lc.get("dry_run"):
                parts.append("Local: dry-run ok" if lc.get("ok") else "Local: dry-run err")
            else:
                parts.append("Local: off (awake)" if (lc.get("ok") and args.keep_awake) else ("Local: off" if lc.get("ok") else "Local: err"))
        if results.get("lock", {}).get("peer") == PEER_LOCK_UNSUPPORTED:
            parts.append("Peer: not locked (unsupported on macOS)")
        print(" | ".join(parts) + f" ({results['total_ms']} ms)")
    return 0 if overall_ok else 1


if __name__ == "__main__":
    sys.exit(main())
