"""Shared pytest setup. Every test runs hermetically: a throwaway config path, no hardware,
standalone mode, and nothing binds the live DeskLux port (18432)."""
from __future__ import annotations

import importlib.machinery
import importlib.util
import os
import sys
import tempfile
from pathlib import Path
from types import ModuleType

import pytest

REPO_ROOT = Path(__file__).resolve().parent.parent

_TMP = tempfile.mkdtemp(prefix="desklux-pytest-")
os.environ["DESKLUX_CONFIG_PATH"] = str(Path(_TMP) / "config.json")
os.environ["DESKLUX_NO_HARDWARE"] = "1"
os.environ["DESKLUX_STANDALONE"] = "1"


def load_script(name: str, relpath: str) -> ModuleType:
    """Import a repository script (including the extensionless macOS CLIs) as a module."""
    path = REPO_ROOT / relpath
    loader = importlib.machinery.SourceFileLoader(name, str(path))
    spec = importlib.util.spec_from_loader(name, loader)
    assert spec is not None
    module = importlib.util.module_from_spec(spec)
    sys.modules[name] = module
    loader.exec_module(module)
    return module


@pytest.fixture(scope="session")
def mcp() -> ModuleType:
    return load_script("desklux_mcp", "mcp/desklux_mcp.py")


@pytest.fixture(scope="session")
def win_desk_off() -> ModuleType:
    return load_script("desklux_win_desk_off", "windows/bin/desk-off.py")


@pytest.fixture(scope="session")
def mac_desk_off() -> ModuleType:
    return load_script("desklux_mac_desk_off", "macos/cli/desk-off")


@pytest.fixture(scope="session")
def mac_desk_brightness() -> ModuleType:
    return load_script("desklux_mac_desk_brightness", "macos/cli/desk-brightness")
