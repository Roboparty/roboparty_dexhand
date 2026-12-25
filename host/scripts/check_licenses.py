#!/usr/bin/env python3
"""NuGet dependency license compliance gate for RP Hand Studio (.NET 10 LTS).

Parses every `obj/project.assets.json` under the solution and inspects each resolved
NuGet package's `.nuspec` license expression / license URL in the global NuGet cache.

Fails (exit code 1) if:
  - Any package matches a forbidden commercial / copyleft prefix (e.g. Avalonia.Accelerate,
    OpenCvSharp4.runtime.win)
  - Any package's SPDX license expression contains a license outside the approved
    permissive allowlist:
      {MIT, Apache-2.0, BSD-2-Clause, BSD-3-Clause, ISC, 0BSD, Unlicense, CC0-1.0, OFL-1.1, MS-PL}
"""

from __future__ import annotations

import json
import os
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Dict, List, Optional, Set, Tuple

ALLOWED_LICENSES: Set[str] = {
    "MIT",
    "Apache-2.0",
    "BSD-2-Clause",
    "BSD-3-Clause",
    "ISC",
    "0BSD",
    "Unlicense",
    "CC0-1.0",
    "OFL-1.1",
    "MS-PL",
}

FORBIDDEN_PACKAGE_PATTERNS: Tuple[str, ...] = (
    "Avalonia.Accelerate",
    "Avalonia.XPF",
    "Dock.Avalonia",
    "OpenCvSharp4.runtime.win",
    "PySide",
    "QtSharp",
)

# Known legacy NuGet licenseUrl mappings for Microsoft/xUnit packages that ship a URL
# rather than an SPDX <license type="expression"> element.
KNOWN_LICENSE_URL_MAP: Dict[str, str] = {
    "https://licenses.nuget.org/MIT": "MIT",
    "https://licenses.nuget.org/Apache-2.0": "Apache-2.0",
    "https://licenses.nuget.org/BSD-2-Clause": "BSD-2-Clause",
    "https://licenses.nuget.org/BSD-3-Clause": "BSD-3-Clause",
    "https://raw.githubusercontent.com/xunit/xunit/main/LICENSE": "Apache-2.0",
    "https://raw.githubusercontent.com/xunit/xunit/master/LICENSE": "Apache-2.0",
    "https://raw.githubusercontent.com/xunit/xunit/master/license.txt": "Apache-2.0",
    "https://raw.githubusercontent.com/xunit/xunit/main/license.txt": "Apache-2.0",
    "https://github.com/dotnet/runtime/blob/main/LICENSE.TXT": "MIT",
    "https://github.com/dotnet/corefx/blob/master/LICENSE.TXT": "MIT",
    "https://github.com/microsoft/vstest/blob/main/LICENSE": "MIT",
    "http://go.microsoft.com/fwlink/?LinkId=329770": "MIT",
    "https://go.microsoft.com/fwlink/?LinkId=329770": "MIT",
    "https://aka.ms/deprecateLicenseUrl": "",
}


def find_nuget_packages_roots(assets_data: dict) -> List[Path]:
    roots: List[Path] = []
    env_dir = os.environ.get("NUGET_PACKAGES")
    if env_dir:
        roots.append(Path(env_dir))
    for folder in (assets_data.get("packageFolders") or {}).keys():
        p = Path(folder)
        if p not in roots:
            roots.append(p)
    default_root = Path.home() / ".nuget" / "packages"
    if default_root not in roots:
        roots.append(default_root)
    return [r for r in roots if r.is_dir()]


def locate_nuspec(pkg_id: str, version: str, roots: List[Path]) -> Optional[Path]:
    id_lower = pkg_id.lower()
    ver_lower = version.lower()
    for root in roots:
        cand = root / id_lower / ver_lower / f"{id_lower}.nuspec"
        if cand.is_file():
            return cand
        pkg_dir = root / id_lower / ver_lower
        if pkg_dir.is_dir():
            for f in pkg_dir.glob("*.nuspec"):
                return f
    return None


def parse_nuspec_license(nuspec_path: Path) -> Tuple[str, str]:
    """Return (license_expression, source_kind)."""
    tree = ET.parse(nuspec_path)
    root = tree.getroot()
    # Handle XML namespaces cleanly
    ns = ""
    if root.tag.startswith("{"):
        ns = root.tag.split("}")[0] + "}"
    meta = root.find(f"{ns}metadata")
    if meta is None:
        return ("", "missing-metadata")

    lic_el = meta.find(f"{ns}license")
    if lic_el is not None:
        lic_type = (lic_el.attrib.get("type") or "").strip().lower()
        lic_text = (lic_el.text or "").strip()
        if lic_type == "expression" and lic_text:
            return (lic_text, "spdx-expression")
        if lic_type == "file" and lic_text:
            # Inspect bundled license file text to confirm permissive license
            lic_file = nuspec_path.parent / lic_text
            if lic_file.is_file():
                body = lic_file.read_text(encoding="utf-8", errors="ignore")
                detected = detect_license_from_text(body)
                if detected:
                    return (detected, f"license-file:{lic_text}")
            return (f"FILE:{lic_text}", "license-file")

    url_el = meta.find(f"{ns}licenseUrl")
    if url_el is not None and (url_el.text or "").strip():
        url = url_el.text.strip()
        mapped = KNOWN_LICENSE_URL_MAP.get(url)
        if mapped:
            return (mapped, f"licenseUrl:{url}")
        if "mit" in url.lower():
            return ("MIT", f"licenseUrl:{url}")
        if "apache" in url.lower() and "2" in url.lower():
            return ("Apache-2.0", f"licenseUrl:{url}")
        return (f"URL:{url}", "licenseUrl")

    return ("", "none")


def detect_license_from_text(text: str) -> Optional[str]:
    low = text.lower()
    if "gpl" in low and "lesser" not in low and "mit" not in low:
        return "GPL"
    if "the mit license" in low or "permission is hereby granted, free of charge" in low:
        return "MIT"
    if "apache license" in low and "version 2.0" in low:
        return "Apache-2.0"
    if "redistribution and use in source and binary forms" in low:
        if "neither the name" in low:
            return "BSD-3-Clause"
        return "BSD-2-Clause"
    if "microsoft public license" in low:
        return "MS-PL"
    return None


def validate_spdx_expression(expr: str) -> bool:
    """Validate simple and compound SPDX expressions (AND / OR / parentheses)."""
    s = (expr or "").strip()
    if not s:
        return False

    # Tokenize into parentheses, AND, OR, and license identifiers
    tokens = re.findall(r"\(|\)|AND|OR|[^\s()]+", s)
    if not tokens:
        return False

    pos = 0

    def parse_or() -> bool:
        nonlocal pos
        left = parse_and()
        while pos < len(tokens) and tokens[pos] == "OR":
            pos += 1
            right = parse_and()
            left = left or right
        return left

    def parse_and() -> bool:
        nonlocal pos
        left = parse_atom()
        while pos < len(tokens) and tokens[pos] == "AND":
            pos += 1
            right = parse_atom()
            left = left and right
        return left

    def parse_atom() -> bool:
        nonlocal pos
        if pos >= len(tokens):
            return False
        tok = tokens[pos]
        if tok == "(":
            pos += 1
            val = parse_or()
            if pos < len(tokens) and tokens[pos] == ")":
                pos += 1
            return val
        pos += 1
        return tok in ALLOWED_LICENSES

    ok = parse_or()
    return ok and pos == len(tokens)


def parse_nuspec_metadata(nuspec_path: Path) -> Tuple[str, str, str, str]:
    """Return (authors, copyright_text, project_url, license_text_snippet)."""
    tree = ET.parse(nuspec_path)
    root = tree.getroot()
    ns = ""
    if root.tag.startswith("{"):
        ns = root.tag.split("}")[0] + "}"
    meta = root.find(f"{ns}metadata")
    if meta is None:
        return ("", "", "", "")
    authors = (meta.findtext(f"{ns}authors") or "").strip()
    copyright_txt = (meta.findtext(f"{ns}copyright") or "").strip()
    project_url = (meta.findtext(f"{ns}projectUrl") or "").strip()
    return (authors, copyright_txt, project_url, "")


def write_third_party_notices(
    out_path: Path,
    seen_packages: Dict[Tuple[str, str], Tuple[str, str, str]],
) -> None:
    lines: List[str] = [
        "RP Hand Studio (.NET 10 LTS + Avalonia UI 11.x Core)",
        "THIRD-PARTY OPEN-SOURCE SOFTWARE NOTICES",
        "========================================================================",
        "",
        "This distribution contains zero Qt / PySide6 / LGPL / GPL GUI components.",
        "All third-party .NET / UI packages below are verified against the",
        "project permissive license allowlist (MIT / Apache-2.0 / BSD-3-Clause).",
        "",
        "Core Runtime:",
        "  - .NET 10 LTS Runtime & Base Class Library — MIT License (Microsoft Corporation)",
        "    https://github.com/dotnet/runtime",
        "",
        "Resolved NuGet Packages:",
        "------------------------------------------------------------------------",
    ]
    for (pkg_id, version), (expr, _src, nuspec_str) in sorted(seen_packages.items()):
        authors, copyright_txt, project_url = "", "", ""
        nuspec_path = Path(nuspec_str)
        if nuspec_path.is_file():
            authors, copyright_txt, project_url, _ = parse_nuspec_metadata(nuspec_path)
        lines.append(f"Package: {pkg_id} {version}")
        lines.append(f"  License:   {expr}")
        if authors:
            lines.append(f"  Authors:   {authors}")
        if copyright_txt:
            lines.append(f"  Copyright: {copyright_txt}")
        if project_url:
            lines.append(f"  URL:       {project_url}")
        lines.append("")
    lines.append("========================================================================")
    lines.append("End of Third-Party Notices.")
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def audit_solution(root_dir: Path, notices_out: Optional[Path] = None) -> int:
    assets_files = sorted(root_dir.rglob("obj/project.assets.json"))
    if not assets_files:
        print(f"[ERROR] No obj/project.assets.json found under {root_dir}. Run `dotnet restore` or `dotnet build` first.")
        return 1

    seen_packages: Dict[Tuple[str, str], Tuple[str, str, str]] = {}
    violations: List[str] = []

    for af in assets_files:
        data = json.loads(af.read_text(encoding="utf-8"))
        roots = find_nuget_packages_roots(data)
        libraries = data.get("libraries") or {}
        for key, info in libraries.items():
            if (info.get("type") or "").lower() != "package":
                continue
            if "/" not in key:
                continue
            pkg_id, version = key.split("/", 1)
            if (pkg_id, version) in seen_packages:
                continue

            for forbidden in FORBIDDEN_PACKAGE_PATTERNS:
                if forbidden.lower() in pkg_id.lower():
                    violations.append(f"FORBIDDEN PACKAGE: {pkg_id} {version} (matched '{forbidden}')")

            nuspec = locate_nuspec(pkg_id, version, roots)
            if nuspec is None:
                seen_packages[(pkg_id, version)] = ("MISSING_NUSPEC", "not-found", str(af))
                violations.append(f"MISSING NUSPEC: {pkg_id} {version}")
                continue

            expr, src = parse_nuspec_license(nuspec)
            seen_packages[(pkg_id, version)] = (expr or "UNKNOWN", src, str(nuspec))
            if not validate_spdx_expression(expr):
                violations.append(f"DISALLOWED LICENSE: {pkg_id} {version} -> '{expr}' ({src})")

    print(f"Audited {len(assets_files)} project.assets.json file(s), {len(seen_packages)} unique NuGet package(s):")
    for (pkg_id, version), (expr, src, _) in sorted(seen_packages.items()):
        status = "OK" if validate_spdx_expression(expr) else "FAIL"
        print(f"  [{status}] {pkg_id} {version} -> {expr} ({src})")

    if violations:
        print("\nLICENSE COMPLIANCE FAILED:")
        for v in violations:
            print(f"  - {v}")
        return 1

    if notices_out is not None:
        write_third_party_notices(notices_out, seen_packages)
        print(f"\nGenerated third-party notices: {notices_out}")

    print("\nLICENSE COMPLIANCE PASSED: 100% approved MIT/Apache/BSD permissive packages.")
    return 0


def main() -> int:
    args = sys.argv[1:]
    root = Path(__file__).resolve().parent.parent
    notices_out: Optional[Path] = None
    i = 0
    while i < len(args):
        if args[i] == "--write-notices" and i + 1 < len(args):
            notices_out = Path(args[i + 1]).resolve()
            i += 2
        elif not args[i].startswith("-"):
            root = Path(args[i]).resolve()
            i += 1
        else:
            i += 1
    return audit_solution(root, notices_out=notices_out)


if __name__ == "__main__":
    sys.exit(main())
