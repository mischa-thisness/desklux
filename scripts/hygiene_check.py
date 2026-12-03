#!/usr/bin/env python3
"""Repository hygiene gate: fail on personal paths, private endpoints and secrets.

Runs in CI and locally (Python 3.9+, stdlib only):

    python3 scripts/hygiene_check.py            # scan the repository this script lives in
    python3 scripts/hygiene_check.py some/dir   # scan another tree

It walks every file under the root, tracked or not (build output and virtualenvs are
skipped), so run it before committing. Placeholders that docs and tests may use are
listed in CONTRIBUTING.md ("Zero-PII Hygiene"). A line that must keep a flagged
literal on purpose (for example a legacy install path kept for upgrades) can carry
the marker ``hygiene: allow`` in a comment.
"""
from __future__ import annotations

import ipaddress
import pathlib
import re
import sys
from typing import Iterator, List, Optional, Tuple

SKIP_DIRS = {".git", "obj", "publish", "publish_stage", "__pycache__", ".venv", ".pytest_cache", "TestResults"}
SKIP_SUFFIXES = {".ico", ".png", ".jpg", ".jpeg", ".gif", ".exe", ".dll", ".pdb", ".pyc", ".icns", ".zip"}
ALLOW_MARKER = "hygiene: allow"

PATTERNS = [
    ("hardcoded_windows_user_path", re.compile(r"C:\\\\?Users\\\\?[A-Za-z0-9._-]+(?!\\<)", re.IGNORECASE)),
    ("hardcoded_macos_user_path", re.compile(r"/Users/(?!<|\$)[A-Za-z0-9._-]+/")),
    ("non_example_tailscale_fqdn", re.compile(r"\b[a-z0-9-]+\.(?!example\.ts\.net\b)[a-z0-9-]+\.ts\.net\b", re.IGNORECASE)),
    ("bearer_literal_secret", re.compile(r"Authorization:\s*Bearer\s+(?!<|test-|wrong-|\$)[A-Za-z0-9._-]{16,}")),
    # The owner's checkout location; install scripts resolve paths next to the app instead.
    ("hardcoded_checkout_path", re.compile(r"Projects[/\\]+desklux\b", re.IGNORECASE)),
]

IPV4_RE = re.compile(r"(?<![\w.])(?:\d{1,3}\.){3}\d{1,3}(?![\w.]|/\d)")
EMAIL_RE = re.compile(r"(?<![\w.%+-])[A-Za-z0-9._%+-]+@([A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,})\b")

# Addresses that may appear in docs, examples and tests. Everything else in a private,
# CGNAT (Tailscale), link-local or public range is treated as a possibly real address.
PLACEHOLDER_IPS = {
    "192.168.1.20",   # example Windows desk PC / Sonos speaker
    "192.168.0.50",   # example Sonos speaker
    "100.64.0.10",    # example Tailscale peer (RFC 6598)
    "100.64.0.20",    # example Tailscale peer (RFC 6598)
    "10.0.0.1",       # validation fixtures
    "10.1.2.3",
    "172.16.0.9",
    "172.31.255.1",
    "169.254.10.10",
    "172.32.0.1",     # just outside 172.16.0.0/12
    "8.8.8.8",        # well-known public resolver, used as a rejected-address fixture
}
DOCUMENTATION_NETS = [ipaddress.IPv4Network(n) for n in ("192.0.2.0/24", "198.51.100.0/24", "203.0.113.0/24")]

EMAIL_ALLOWED_TLDS = {"example", "invalid", "test", "localhost"}
EMAIL_ALLOWED_DOMAINS = {"example.com", "example.org", "example.net", "users.noreply.github.com"}
EMAIL_ALLOWED_LOCALS = {"noreply", "no-reply", "git"}
FILE_LIKE_TLDS = {"png", "jpg", "jpeg", "gif", "svg", "ico", "icns", "pdf", "json", "md", "txt", "py", "cs", "swift"}


def ip_violation(text: str) -> Optional[str]:
    try:
        ip = ipaddress.IPv4Address(text)
    except ValueError:
        return None  # not an address (version string, leading zeros, octet > 255)
    if text in PLACEHOLDER_IPS or ip.is_loopback or ip.is_unspecified or ip.is_multicast or ip.is_reserved:
        return None
    if any(ip in net for net in DOCUMENTATION_NETS):
        return None
    return text


def email_violation(match: "re.Match[str]") -> Optional[str]:
    address = match.group(0)
    local, _, domain = address.partition("@")
    domain = domain.lower()
    labels = domain.split(".")
    if labels[-1] in FILE_LIKE_TLDS:
        return None  # e.g. icon_16x16@2x.png
    if local.lower() in EMAIL_ALLOWED_LOCALS or "example" in labels or labels[-1] in EMAIL_ALLOWED_TLDS:
        return None
    if any(domain == d or domain.endswith("." + d) for d in EMAIL_ALLOWED_DOMAINS):
        return None
    return address


def is_skipped(rel: pathlib.Path) -> bool:
    parts = rel.parts
    if any(part in SKIP_DIRS for part in parts):
        return True
    # Build output of windows/DeskLuxWin and windows/DeskLuxWin.Tests (windows/bin holds sources).
    if len(parts) >= 4 and parts[0] == "windows" and parts[1].startswith("DeskLuxWin") and parts[2] == "bin":
        return True
    return rel.suffix.lower() in SKIP_SUFFIXES


def scan_text(text: str) -> Iterator[Tuple[int, str, str]]:
    for lineno, line in enumerate(text.splitlines(), 1):
        if ALLOW_MARKER in line:
            continue
        for label, rx in PATTERNS:
            for m in rx.finditer(line):
                val = m.group(0)
                # Ignore generic example placeholders
                if "your-user" in val.lower() or "username" in val.lower():
                    continue
                yield lineno, label, val
        for m in IPV4_RE.finditer(line):
            hit = ip_violation(m.group(0))
            if hit:
                yield lineno, "non_placeholder_ip_address", hit
        for m in EMAIL_RE.finditer(line):
            hit = email_violation(m)
            if hit:
                yield lineno, "non_example_email_address", hit


def scan(root: pathlib.Path) -> List[str]:
    hits = []
    for p in sorted(root.rglob("*")):
        rel = p.relative_to(root)
        if not p.is_file() or is_skipped(rel):
            continue
        try:
            text = p.read_text(encoding="utf-8", errors="ignore")
        except Exception:
            continue
        for lineno, label, val in scan_text(text):
            hits.append(f"{rel.as_posix()}:{lineno}: [{label}] {val}")
    return hits


def main(argv: List[str]) -> int:
    root = pathlib.Path(argv[1]) if len(argv) > 1 else pathlib.Path(__file__).resolve().parent.parent
    hits = scan(root)
    if hits:
        print("Hygiene violations found:\n" + "\n".join(hits), file=sys.stderr)
        return 1
    print("Hygiene check passed: 0 violations.")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
