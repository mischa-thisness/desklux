"""spec/golden/curve_vectors.json against the two Python implementations.

The same file is asserted by windows/DeskLuxWin.Tests (C#). Change a vector only when the
behaviour change is intended for every implementation.
"""
from __future__ import annotations

import copy
import json
from pathlib import Path

import pytest

REPO_ROOT = Path(__file__).resolve().parent.parent

VECTORS = json.loads((REPO_ROOT / "spec" / "golden" / "curve_vectors.json").read_text(encoding="utf-8"))


def _merge(base, over):
    out = copy.deepcopy(base)
    for key, value in over.items():
        if isinstance(value, dict) and isinstance(out.get(key), dict):
            out[key] = _merge(out[key], value)
        else:
            out[key] = copy.deepcopy(value)
    return out


def _cfg(module, name):
    return _merge(module.DEFAULT_CONFIG, VECTORS["configs"][name])


def _cases(key):
    return [pytest.param(c, id=f"{key}-{i}") for i, c in enumerate(VECTORS[key])]


def test_vector_file_covers_every_mapping():
    expected = {
        "interp_forward", "interp_inverse", "clamp_target_nits", "step_nits", "nits_to_legion_wmi",
        "legion_wmi_to_nits", "nits_to_swift_sdr_percent", "swift_sdr_percent_to_nits",
        "nits_to_retina_nits", "retina_nits_to_target_nits", "nits_to_swift_hdr_sdr_white",
    }
    assert expected <= set(VECTORS)
    assert all(VECTORS[k] for k in expected)


def test_python_defaults_match_between_mcp_and_desk_brightness(mcp, mac_desk_brightness):
    for key in ("nitsSteps", "displays", "lockToSwiftMax"):
        assert mcp.DEFAULT_CONFIG[key] == mac_desk_brightness.DEFAULT_CONFIG[key], key


@pytest.mark.parametrize("case", _cases("interp_forward"))
def test_interp_forward(mcp, mac_desk_brightness, case):
    assert mcp.interp_forward(case["curve"], case["x"]) == pytest.approx(case["expected"], abs=1e-9)
    assert mac_desk_brightness.interp_forward(case["curve"], case["x"]) == pytest.approx(case["expected"], abs=1e-9)


@pytest.mark.parametrize("case", _cases("interp_inverse"))
def test_interp_inverse(mcp, case):
    assert mcp.interp_inverse(case["curve"], case["y"]) == pytest.approx(case["expected"], abs=1e-9)


@pytest.mark.parametrize("case", _cases("clamp_target_nits"))
def test_clamp_target_nits(mcp, mac_desk_brightness, case):
    assert mcp.clamp_target_nits(_cfg(mcp, case["config"]), case["nits"]) == case["expected"]
    assert mac_desk_brightness.clamp_nits(_cfg(mac_desk_brightness, case["config"]), case["nits"]) == case["expected"]


@pytest.mark.parametrize("case", _cases("step_nits"))
def test_step_nits(mcp, mac_desk_brightness, case):
    args = (case["current"], case["delta"])
    assert mcp.step_nits(_cfg(mcp, case["config"]), *args) == case["expected"]
    assert mac_desk_brightness.step_nits(_cfg(mac_desk_brightness, case["config"]), *args) == case["expected"]


@pytest.mark.parametrize("case", _cases("nits_to_legion_wmi"))
def test_nits_to_legion_wmi(mcp, case):
    assert mcp.nits_to_legion_wmi(_cfg(mcp, case["config"]), case["nits"]) == case["expected"]


@pytest.mark.parametrize("case", _cases("legion_wmi_to_nits"))
def test_legion_wmi_to_nits(mcp, case):
    assert mcp.legion_wmi_to_nits(_cfg(mcp, case["config"]), case["wmi"]) == pytest.approx(case["expected"], abs=1e-9)


@pytest.mark.parametrize("case", _cases("nits_to_swift_sdr_percent"))
def test_nits_to_swift_sdr_percent(mcp, mac_desk_brightness, case):
    assert mcp.nits_to_swift_sdr_pct(_cfg(mcp, case["config"]), case["nits"]) == case["expected"]
    # desk-brightness drives BetterDisplay with the unrounded fraction of the same curve value.
    frac = mac_desk_brightness.nits_to_swift_01(_cfg(mac_desk_brightness, case["config"]), case["nits"])
    assert abs(frac * 100.0 - case["expected"]) <= 0.5 + 1e-6


@pytest.mark.parametrize("case", _cases("swift_sdr_percent_to_nits"))
def test_swift_sdr_percent_to_nits(mcp, case):
    assert mcp.swift_sdr_pct_to_nits(_cfg(mcp, case["config"]), case["percent"]) == pytest.approx(case["expected"], abs=1e-9)


@pytest.mark.parametrize("case", _cases("nits_to_retina_nits"))
def test_nits_to_retina_nits(mcp, mac_desk_brightness, case):
    assert mcp.nits_to_retina_nits(_cfg(mcp, case["config"]), case["nits"]) == pytest.approx(case["expected"], abs=1e-9)
    assert mac_desk_brightness.nits_to_retina(_cfg(mac_desk_brightness, case["config"]), case["nits"]) == pytest.approx(
        case["expected"], abs=1e-9
    )


@pytest.mark.parametrize("case", _cases("retina_nits_to_target_nits"))
def test_retina_nits_to_target_nits(mac_desk_brightness, case):
    got = mac_desk_brightness.retina_to_target_nits(_cfg(mac_desk_brightness, case["config"]), case["retina_nits"])
    assert got == pytest.approx(case["expected"], abs=1e-9)
