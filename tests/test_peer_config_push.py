"""Config push sends only the calibration keys in spec/contracts/peer-config-push.json.

The C# side is asserted by windows/DeskLuxWin.Tests (ConfigPushTests). The Swift app cannot be
built on every CI runner, so its key list and merge command are checked from the source here."""
from __future__ import annotations

import json
import re

from conftest import REPO_ROOT

CONTRACT = json.loads((REPO_ROOT / "spec" / "contracts" / "peer-config-push.json").read_text(encoding="utf-8"))
SWIFT_SOURCES = REPO_ROOT / "macos" / "DeskLux" / "Sources"
CS_SOURCES = REPO_ROOT / "windows" / "DeskLuxWin" / "Services"


def _string_list(pattern: str, text: str) -> list[str]:
    m = re.search(pattern, text)
    assert m, pattern
    return re.findall(r'"([^"]+)"', m.group(1))


def test_contract_keys_are_disjoint():
    assert not set(CONTRACT["push_keys"]) & set(CONTRACT["never_pushed"])


def test_swift_push_keys_match_contract():
    src = (SWIFT_SOURCES / "DeskLuxConfig.swift").read_text(encoding="utf-8")
    assert _string_list(r"static let peerPushKeys = \[([^\]]*)\]", src) == CONTRACT["push_keys"]


def test_csharp_push_keys_match_contract():
    src = (CS_SOURCES / "DeskLuxConfig.cs").read_text(encoding="utf-8")
    assert _string_list(r"PeerPushKeys = new\[\] \{([^}]*)\}", src) == CONTRACT["push_keys"]


def test_no_push_path_sends_the_whole_config():
    # Every push goes through the subset builders; the full serialisers must never feed a push.
    swift = "\n".join(p.read_text(encoding="utf-8") for p in SWIFT_SOURCES.glob("*.swift"))
    assert "pushConfigToLegion(json" not in swift
    assert "func pushConfigToLegion(_ config: DeskLuxConfig)" in swift
    assert "toPeerPushJSONString()" in swift
    cs = "\n".join(p.read_text(encoding="utf-8") for p in (REPO_ROOT / "windows" / "DeskLuxWin").rglob("*.cs")
                   if "obj" not in p.parts and "bin" not in p.parts)
    assert "PushConfigToMacAsync(DeskLuxConfig config" in cs
    assert not re.search(r"PushConfigToMacAsync\([^)]*ToJson\(\)", cs)


def test_swift_windows_merge_command_fails_closed():
    src = (SWIFT_SOURCES / "DisplayBridges.swift").read_text(encoding="utf-8")
    body = re.search(r'static func configPushCommand.*?return """(.*?)"""', src, re.S).group(1)
    assert "$ErrorActionPreference = 'Stop'" in body
    assert "ConvertFrom-Json" in body and "Add-Member" in body
    # SYNCED is the last statement of the try block, after the move.
    assert body.index("Move-Item") < body.index("Write-Output 'SYNCED'") < body.index("catch {")
    assert "exit 1" in body
