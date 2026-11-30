#!/usr/bin/env python3

# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 IcedVodka
# Copyright (C) 2026 wentywenty
# Copyright (C) 2026 cwl
# Copyright (C) 2026 Guangxin YANG

"""Single-source version management for the rphand package.

``VERSION`` is the only file edited by hand. ``--sync`` rewrites the derived
copies (pyproject, CMake, ROS package.xml, Debian changelog); ``--check`` is
the default and fails when a copy drifts.
"""
from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]

DERIVED = (
    ("pyproject.toml", r'(?m)^version\s*=\s*"([^"]+)"', 'version = "{version}"'),
    ("ros2/rphand_ros/package.xml", r"<version>\s*([^<\s]+)\s*</version>", "<version>{version}</version>"),
    ("uv.lock", r'(?m)^name = "rphand"\nversion = "([^"]+)"', 'name = "rphand"\nversion = "{version}"'),
)
CHANGELOG = "debian/changelog"
CHANGELOG_RE = re.compile(r"^(roboparty-dexhand\s+\()([^)]*)-(\d+)\)", re.M)


def read_version() -> str:
    version = (ROOT / "VERSION").read_text(encoding="utf-8").strip()
    if not re.fullmatch(r"\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?", version):
        sys.exit(f"invalid VERSION: {version!r}")
    return version


def current() -> dict[str, str]:
    version = read_version()
    found = {}
    for path, pattern, _ in DERIVED:
        match = re.search(pattern, (ROOT / path).read_text(encoding="utf-8"), re.M)
        if not match:
            sys.exit(f"version marker not found in {path}")
        found[path] = match.group(1)
    changelog = (ROOT / CHANGELOG).read_text(encoding="utf-8").splitlines()
    match = CHANGELOG_RE.match(changelog[0]) if changelog else None
    if not match:
        sys.exit(f"version not found in {CHANGELOG}")
    found[CHANGELOG] = match.group(2)
    return found


def sync(version: str) -> None:
    for path, pattern, template in DERIVED:
        target = ROOT / path
        text = target.read_text(encoding="utf-8")
        updated, count = re.subn(pattern, template.format(version=version), text, count=1, flags=re.M)
        if count != 1:
            sys.exit(f"version marker not found in {path}")
        if updated != text:
            target.write_text(updated, encoding="utf-8")
            print(f"updated {path}")

    target = ROOT / CHANGELOG
    text = target.read_text(encoding="utf-8")
    updated, count = CHANGELOG_RE.subn(lambda m: f"{m.group(1)}{version}-{m.group(3)})", text, count=1)
    if count != 1:
        sys.exit(f"version not found in {CHANGELOG}")
    if updated != text:
        target.write_text(updated, encoding="utf-8")
        print(f"updated {CHANGELOG} (kept Debian revision)")


def check(version: str) -> int:
    stale = {path: value for path, value in current().items() if value != version}
    if stale:
        for path, value in stale.items():
            print(f"{path}: {value} != VERSION {version}", file=sys.stderr)
        print("run: python scripts/version.py --sync", file=sys.stderr)
        return 1
    print(f"all version declarations match: {version}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_mutually_exclusive_group()
    group.add_argument("--sync", action="store_true", help="rewrite derived files from VERSION")
    group.add_argument("--check", action="store_true", help="verify derived files (default)")
    args = parser.parse_args()
    version = read_version()
    if args.sync:
        sync(version)
        return check(version)
    return check(version)


if __name__ == "__main__":
    raise SystemExit(main())
