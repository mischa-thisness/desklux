#!/usr/bin/env python3
"""
validate_config.py - check DeskLux config files against config/config.schema.json.

Pure Python 3.9+ stdlib (no jsonschema package). It implements exactly the JSON Schema
keywords the schema uses and fails on any other keyword, so the schema cannot quietly
grow rules this checker ignores.

Usage:
  python3 config/validate_config.py FILE [FILE ...]      # '-' reads stdin
  python3 config/validate_config.py --strict FILE        # also: every listed key present, no unlisted keys
  python3 config/validate_config.py --defaults FILE      # --strict, and every value equals the schema default

CI runs --strict on config/config.example.json and --defaults on the output of each
implementation's --print-default-config switch.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
from pathlib import Path
from typing import Any, Dict, List, Optional

SCHEMA_PATH = Path(__file__).resolve().parent / "config.schema.json"

ANNOTATION_KEYWORDS = {"$schema", "$id", "$defs", "title", "description", "default", "examples"}
VALIDATION_KEYWORDS = {
    "$ref", "type", "enum", "properties", "additionalProperties", "required",
    "items", "minItems", "maxItems", "minimum", "maximum", "pattern", "minLength",
}


def _type_ok(value: Any, type_name: str) -> bool:
    if type_name == "object":
        return isinstance(value, dict)
    if type_name == "array":
        return isinstance(value, list)
    if type_name == "string":
        return isinstance(value, str)
    if type_name == "boolean":
        return isinstance(value, bool)
    if type_name == "null":
        return value is None
    if type_name == "number":
        return isinstance(value, (int, float)) and not isinstance(value, bool)
    if type_name == "integer":
        if isinstance(value, bool):
            return False
        return isinstance(value, int) or (isinstance(value, float) and value.is_integer())
    raise ValueError(f"unsupported type name in schema: {type_name!r}")


def _json_equal(a: Any, b: Any) -> bool:
    """JSON equality: 240 == 240.0, but true != 1."""
    if isinstance(a, bool) or isinstance(b, bool):
        return isinstance(a, bool) and isinstance(b, bool) and a == b
    if isinstance(a, (int, float)) and isinstance(b, (int, float)):
        return float(a) == float(b)
    if isinstance(a, dict) and isinstance(b, dict):
        return a.keys() == b.keys() and all(_json_equal(a[k], b[k]) for k in a)
    if isinstance(a, list) and isinstance(b, list):
        return len(a) == len(b) and all(_json_equal(x, y) for x, y in zip(a, b))
    return type(a) is type(b) and a == b


class Validator:
    def __init__(self, root: Dict[str, Any], strict: bool = False, defaults: bool = False) -> None:
        self.root = root
        self.strict = strict or defaults
        self.defaults = defaults
        self.errors: List[str] = []

    def _resolve(self, schema: Dict[str, Any]) -> Dict[str, Any]:
        ref = schema.get("$ref")
        if ref is None:
            return schema
        if not isinstance(ref, str) or not ref.startswith("#/"):
            raise ValueError(f"unsupported $ref: {ref!r}")
        node: Any = self.root
        for part in ref[2:].split("/"):
            node = node[part]
        merged = dict(node)
        merged.update({k: v for k, v in schema.items() if k != "$ref"})
        return merged

    def check(self, value: Any, schema: Dict[str, Any], path: str = "$", compare_defaults: Optional[bool] = None) -> None:
        if compare_defaults is None:
            compare_defaults = self.defaults
        unknown = set(schema) - ANNOTATION_KEYWORDS - VALIDATION_KEYWORDS
        if unknown:
            raise ValueError(f"schema at {path} uses keywords this validator does not implement: {sorted(unknown)}")
        schema = self._resolve(schema)

        if "type" in schema:
            types = schema["type"] if isinstance(schema["type"], list) else [schema["type"]]
            if not any(_type_ok(value, t) for t in types):
                self.errors.append(f"{path}: expected {' or '.join(types)}, got {type(value).__name__} ({value!r})")
                return
        if "enum" in schema and not any(_json_equal(value, e) for e in schema["enum"]):
            self.errors.append(f"{path}: {value!r} is not one of {schema['enum']}")

        if isinstance(value, (int, float)) and not isinstance(value, bool):
            if "minimum" in schema and value < schema["minimum"]:
                self.errors.append(f"{path}: {value} is below minimum {schema['minimum']}")
            if "maximum" in schema and value > schema["maximum"]:
                self.errors.append(f"{path}: {value} is above maximum {schema['maximum']}")

        if isinstance(value, str):
            if "minLength" in schema and len(value) < schema["minLength"]:
                self.errors.append(f"{path}: shorter than {schema['minLength']} characters")
            if "pattern" in schema and re.search(schema["pattern"], value) is None:
                self.errors.append(f"{path}: {value!r} does not match {schema['pattern']}")

        # A node with its own default is compared as a whole; its children are then not
        # compared against their per-item defaults (those describe a newly added item).
        if compare_defaults and "default" in schema and not _json_equal(value, schema["default"]):
            self.errors.append(f"{path}: default is {value!r}, schema says {schema['default']!r}")
        below = compare_defaults and "default" not in schema

        if isinstance(value, list):
            if "minItems" in schema and len(value) < schema["minItems"]:
                self.errors.append(f"{path}: needs at least {schema['minItems']} items, has {len(value)}")
            if "maxItems" in schema and len(value) > schema["maxItems"]:
                self.errors.append(f"{path}: allows at most {schema['maxItems']} items, has {len(value)}")
            if isinstance(schema.get("items"), dict):
                for i, item in enumerate(value):
                    self.check(item, schema["items"], f"{path}[{i}]", below)

        if isinstance(value, dict):
            props: Dict[str, Any] = schema.get("properties") or {}
            for key in schema.get("required") or []:
                if key not in value:
                    self.errors.append(f"{path}: missing required key '{key}'")
            extra = schema.get("additionalProperties", True)
            for key, item in value.items():
                child = f"{path}.{key}"
                if key in props:
                    self.check(item, props[key], child, below)
                elif isinstance(extra, dict):
                    self.check(item, extra, child, below)
                elif extra is False or (self.strict and props):
                    self.errors.append(f"{child}: key is not defined in the schema")
            if self.strict:
                for key, sub in props.items():
                    sub = self._resolve(sub)
                    nullable = "null" in (sub.get("type") if isinstance(sub.get("type"), list) else [])
                    if key not in value and not nullable:
                        self.errors.append(f"{path}: key '{key}' is defined in the schema but missing")



def validate(instance: Any, schema: Optional[Dict[str, Any]] = None, strict: bool = False, defaults: bool = False) -> List[str]:
    if schema is None:
        schema = json.loads(SCHEMA_PATH.read_text(encoding="utf-8"))
    v = Validator(schema, strict=strict, defaults=defaults)
    v.check(instance, schema)
    return v.errors


def main() -> int:
    parser = argparse.ArgumentParser(description="Validate DeskLux config files against config/config.schema.json")
    parser.add_argument("files", nargs="+", help="config files to check ('-' for stdin)")
    parser.add_argument("--strict", action="store_true", help="also require every schema key and reject unlisted keys")
    parser.add_argument("--defaults", action="store_true", help="--strict, and every value must equal the schema default")
    parser.add_argument("--schema", default=str(SCHEMA_PATH), help="schema file (default: config/config.schema.json)")
    args = parser.parse_args()

    schema = json.loads(Path(args.schema).read_text(encoding="utf-8"))
    failed = False
    for name in args.files:
        label = "<stdin>" if name == "-" else name
        try:
            raw = sys.stdin.buffer.read() if name == "-" else Path(name).read_bytes()
            instance = json.loads(raw.decode("utf-8-sig"))
        except Exception as exc:
            print(f"{label}: cannot read as JSON: {exc}", file=sys.stderr)
            failed = True
            continue
        errors = validate(instance, schema, strict=args.strict, defaults=args.defaults)
        if errors:
            failed = True
            print(f"{label}: {len(errors)} problem(s)", file=sys.stderr)
            for e in errors:
                print(f"  {e}", file=sys.stderr)
        else:
            print(f"{label}: ok")
    return 1 if failed else 0


if __name__ == "__main__":
    raise SystemExit(main())
