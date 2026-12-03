"""scripts/hygiene_check.py flags personal data and lets documented placeholders through.

Flagged samples are split with "+" so this file itself passes the hygiene gate.
"""
import importlib.util
import pathlib

import pytest

ROOT = pathlib.Path(__file__).resolve().parent.parent
_spec = importlib.util.spec_from_file_location("hygiene_check", ROOT / "scripts" / "hygiene_check.py")
hygiene = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(hygiene)


def labels(text):
    return [label for _, label, _ in hygiene.scan_text(text)]


@pytest.mark.parametrize(
    "text,label",
    [
        ("peer = 100.101." + "102.103", "non_placeholder_ip_address"),
        ("sonosIp: 192.168." + "178.23", "non_placeholder_ip_address"),
        ("host 10.20." + "30.40 here", "non_placeholder_ip_address"),
        ("contact: someone" + "@gmail.com", "non_example_email_address"),
        ("cd ~/Projects/" + "desklux", "hardcoded_checkout_path"),
        ("mac.tailabc12" + ".ts.net", "non_example_tailscale_fqdn"),
        ("Authorization: " + "Bearer abcdefghijklmnopqrstuvwxyz", "bearer_literal_secret"),
    ],
)
def test_flags_personal_data(text, label):
    assert label in labels(text)


@pytest.mark.parametrize(
    "text",
    [
        "http://127.0.0.1:18432/mcp",
        "bind 0.0.0.0",
        "peer 100.64.0.10 and 192.168.1.20",
        "doc range 192.0.2.10, 198.51.100.7, 203.0.113.9",
        'networks ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")',
        "mask 255.255.255.0",
        "bad octets 10.0.0.256 and 192.168.001.20",
        "user@example.com pw@studio-mac.example.ts.net b@host.example",
        "icon_16x16@2x.png",
        "Authorization: Bearer <token>",
        r'legacy = r"%USERPROFILE%\Projects\desklux\x.exe"  # hygiene: allow (legacy path)',
    ],
)
def test_allows_placeholders(text):
    assert labels(text) == []


def test_scan_skips_build_output_and_reports_paths(tmp_path):
    (tmp_path / "docs").mkdir()
    (tmp_path / "docs" / "a.md").write_text("ok\nmail me: owner" + "@personal-domain.org\n", encoding="utf-8")
    (tmp_path / ".venv").mkdir()
    (tmp_path / ".venv" / "pyvenv.cfg").write_text("home = 10.9." + "8.7\n", encoding="utf-8")
    hits = hygiene.scan(tmp_path)
    assert hits == ["docs/a.md:2: [non_example_email_address] owner" + "@personal-domain.org"]

