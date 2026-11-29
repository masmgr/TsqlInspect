#!/usr/bin/env python3
"""Parse Roslyn code metrics SARIF and Coverlet Cobertura coverage to produce
complexity/CRAP reports and enforce baseline ratchets.

Uses Python 3 standard library only.
"""

from __future__ import annotations

import argparse
import glob
import json
import math
import re
import sys
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path
from typing import Any
from urllib.parse import unquote, urlparse

RULE_IDS = ("CA1501", "CA1502", "CA1505", "CA1506")

RE_CA1501 = re.compile(r"^'([^']+)'.*?'(\d+)'\s+levels deep")
RE_CA1502 = re.compile(r"^'([^']+)' has a cyclomatic complexity of '(\d+)'")
RE_CA1505 = re.compile(r"^'([^']+)' has a maintainability index of '(\d+)'")
RE_CA1506 = re.compile(
    r"^'([^']+)' is coupled with '(\d+)' different types from '(\d+)' different namespaces"
)
RE_QUOTED_SYMBOL = re.compile(r"^'([^']+)'")
RE_QUOTED_INT = re.compile(r"'(\d+)'")
RE_TYPE_DECL = re.compile(r"\b(class|struct|record|interface|enum)\b")
RE_STATE_MACHINE = re.compile(r"[+/]<(.+)>d__\d+$")
RE_GENERIC_ARITY = re.compile(r"`+\d+$")


@dataclass
class RawMetric:
    rule_id: str
    symbol: str
    rel_file: str
    start_line: int
    value: int
    namespaces: int | None = None


@dataclass
class CoverageMethod:
    rel_file: str
    method_name: str
    class_name: str
    line_rate: float
    branch_rate: float | None
    min_line: int | None
    max_line: int | None


def normalize_uri_to_rel_path(uri: str, repo_root: Path) -> str:
    if not uri:
        return ""
    parsed = urlparse(uri)
    if parsed.scheme == "file":
        raw_path = unquote(parsed.path)
        if re.match(r"^/[A-Za-z]:/", raw_path):
            raw_path = raw_path[1:]
    else:
        raw_path = unquote(uri)

    posix_raw = raw_path.replace("\\", "/")
    posix_root = repo_root.resolve().as_posix().rstrip("/")

    # Case-insensitive prefix strip for Windows compatibility
    if posix_raw.lower().startswith(posix_root.lower() + "/"):
        return posix_raw[len(posix_root) + 1 :]
    if "/src/" in posix_raw:
        return posix_raw[posix_raw.index("/src/") + 1 :]
    return posix_raw.lstrip("./")


def extract_location(result: dict[str, Any]) -> tuple[str, int]:
    locations = result.get("locations") or []
    if not locations:
        return "", 0
    loc = locations[0]
    phys = loc.get("physicalLocation") or loc.get("resultFile") or {}
    uri = ""
    if "artifactLocation" in phys and isinstance(phys["artifactLocation"], dict):
        uri = phys["artifactLocation"].get("uri") or ""
    elif "uri" in phys:
        uri = phys.get("uri") or ""
    region = phys.get("region") or {}
    start_line = int(region.get("startLine") or 0)
    return uri, start_line


def extract_message_text(result: dict[str, Any]) -> str:
    msg = result.get("message")
    if isinstance(msg, dict):
        return str(msg.get("text") or "")
    return str(msg or "")


def parse_sarif(sarif_path: Path, repo_root: Path) -> list[RawMetric]:
    data = json.loads(sarif_path.read_text(encoding="utf-8-sig"))
    runs = data.get("runs") or []
    if not runs:
        return []

    results = runs[0].get("results") or []
    metrics: list[RawMetric] = []

    for r in results:
        rule_id = r.get("ruleId")
        if rule_id not in RULE_IDS:
            continue

        uri, start_line = extract_location(r)
        rel_file = normalize_uri_to_rel_path(uri, repo_root)
        if not rel_file.startswith("src/") or "/obj/" in f"/{rel_file}":
            continue

        msg = extract_message_text(r)
        namespaces: int | None = None

        if rule_id == "CA1501":
            m = RE_CA1501.match(msg)
            if m:
                symbol, val = m.group(1), int(m.group(2))
            else:
                ms = RE_QUOTED_SYMBOL.match(msg)
                mv = RE_QUOTED_INT.findall(msg)
                if not ms or not mv:
                    continue
                symbol, val = ms.group(1), int(mv[0])
        elif rule_id == "CA1502":
            m = RE_CA1502.match(msg)
            if not m:
                continue
            symbol, val = m.group(1), int(m.group(2))
        elif rule_id == "CA1505":
            m = RE_CA1505.match(msg)
            if not m:
                continue
            symbol, val = m.group(1), int(m.group(2))
        elif rule_id == "CA1506":
            m = RE_CA1506.match(msg)
            if not m:
                continue
            symbol, val, namespaces = m.group(1), int(m.group(2)), int(m.group(3))
        else:
            continue

        metrics.append(
            RawMetric(
                rule_id=rule_id,
                symbol=symbol,
                rel_file=rel_file,
                start_line=start_line,
                value=val,
                namespaces=namespaces,
            )
        )

    return metrics


def read_source_lines(repo_root: Path, rel_file: str, cache: dict[str, list[str]]) -> list[str]:
    if rel_file not in cache:
        full_path = repo_root / rel_file
        if full_path.is_file():
            cache[rel_file] = full_path.read_text(encoding="utf-8-sig", errors="replace").splitlines()
        else:
            cache[rel_file] = []
    return cache[rel_file]


def is_type_declaration(repo_root: Path, rel_file: str, start_line: int, cache: dict[str, list[str]]) -> bool:
    if start_line <= 0:
        return False
    lines = read_source_lines(repo_root, rel_file, cache)
    if not lines:
        return False
    for idx in (start_line - 1, start_line - 2):
        if 0 <= idx < len(lines) and RE_TYPE_DECL.search(lines[idx]):
            return True
    return False


def normalize_cobertura_path(filename: str, sources: list[str], repo_root: Path) -> str:
    norm_file = filename.replace("\\", "/").lstrip("./")
    posix_root = repo_root.resolve().as_posix().rstrip("/")

    for src in sources:
        norm_src = src.replace("\\", "/").rstrip("/")
        combined = f"{norm_src}/{norm_file}"
        if combined.lower().startswith(posix_root.lower() + "/"):
            return combined[len(posix_root) + 1 :]
        if "/src/" in combined:
            return combined[combined.index("/src/") + 1 :]

    if norm_file.lower().startswith(posix_root.lower() + "/"):
        return norm_file[len(posix_root) + 1 :]
    if "/src/" in norm_file:
        return norm_file[norm_file.index("/src/") + 1 :]
    if norm_file.startswith("src/"):
        return norm_file
    return norm_file


def parse_cobertura(pattern: str, repo_root: Path) -> dict[str, list[CoverageMethod]]:
    matched_files = sorted(glob.glob(pattern, recursive=True))
    if not matched_files and Path(pattern).is_file():
        matched_files = [pattern]

    by_file: dict[str, list[CoverageMethod]] = {}
    if not matched_files:
        return by_file

    tree = ET.parse(matched_files[0])
    root = tree.getroot()
    sources = [s.text.strip() for s in root.findall("./sources/source") if s.text and s.text.strip()]

    for cls in root.findall(".//class"):
        filename = cls.attrib.get("filename") or ""
        class_name = cls.attrib.get("name") or ""
        rel_file = normalize_cobertura_path(filename, sources, repo_root)
        if not rel_file:
            continue

        sm_match = RE_STATE_MACHINE.search(class_name)
        for meth in cls.findall("./methods/method"):
            raw_name = meth.attrib.get("name") or ""
            if not raw_name:
                continue

            if raw_name == "MoveNext" and sm_match:
                method_name = sm_match.group(1)
            else:
                method_name = RE_GENERIC_ARITY.sub("", raw_name)

            try:
                line_rate = float(meth.attrib.get("line-rate", "0"))
            except ValueError:
                continue

            branch_attr = meth.attrib.get("branch-rate")
            branch_rate: float | None = None
            if branch_attr is not None:
                try:
                    branch_rate = float(branch_attr)
                except ValueError:
                    branch_rate = None

            line_nums: list[int] = []
            for ln in meth.findall("./lines/line"):
                num_str = ln.attrib.get("number")
                if num_str and num_str.isdigit():
                    line_nums.append(int(num_str))

            min_line = min(line_nums) if line_nums else None
            max_line = max(line_nums) if line_nums else None

            by_file.setdefault(rel_file.lower(), []).append(
                CoverageMethod(
                    rel_file=rel_file,
                    method_name=method_name,
                    class_name=class_name,
                    line_rate=line_rate,
                    branch_rate=branch_rate,
                    min_line=min_line,
                    max_line=max_line,
                )
            )

    return by_file


def match_coverage(
    rel_file: str,
    start_line: int,
    symbol: str,
    cov_by_file: dict[str, list[CoverageMethod]],
) -> CoverageMethod | None:
    candidates = cov_by_file.get(rel_file.lower())
    if not candidates:
        return None

    clean_symbol = RE_GENERIC_ARITY.sub("", symbol)
    exact = [
        c
        for c in candidates
        if c.method_name == clean_symbol or c.method_name == symbol
    ]
    if not exact:
        return None
    if len(exact) == 1:
        return exact[0]

    def sort_key(c: CoverageMethod) -> tuple[int, int]:
        if c.min_line is None:
            return (2, 999999)
        if c.min_line >= start_line and (c.min_line - start_line) <= 30:
            return (0, c.min_line - start_line)
        return (1, abs(c.min_line - start_line))

    return min(exact, key=sort_key)


def compute_crap(cc: int, line_rate: float) -> float:
    cov = max(0.0, min(1.0, line_rate))
    return round((cc**2) * ((1.0 - cov) ** 3) + cc, 1)


def percentile(sorted_vals: list[int], pct: float) -> float:
    if not sorted_vals:
        return 0.0
    if len(sorted_vals) == 1:
        return float(sorted_vals[0])
    idx = (len(sorted_vals) - 1) * pct
    lo = math.floor(idx)
    hi = math.ceil(idx)
    if lo == hi:
        return float(sorted_vals[lo])
    frac = idx - lo
    return round(sorted_vals[lo] * (1.0 - frac) + sorted_vals[hi] * frac, 2)


def assemble_report(
    raw_metrics: list[RawMetric],
    cov_by_file: dict[str, list[CoverageMethod]],
    repo_root: Path,
    baseline: dict[str, Any] | None,
) -> dict[str, Any]:
    source_cache: dict[str, list[str]] = {}

    members_map: dict[tuple[str, int, str], dict[str, Any]] = {}
    ca1505_by_key: dict[tuple[str, int, str], int] = {}
    ca1506_list: list[RawMetric] = []
    inheritance_list: list[dict[str, Any]] = []

    for m in raw_metrics:
        key = (m.rel_file, m.start_line, m.symbol)
        if m.rule_id == "CA1502":
            members_map[key] = {
                "symbol": m.symbol,
                "file": m.rel_file,
                "line": m.start_line,
                "cyclomaticComplexity": m.value,
                "maintainabilityIndex": None,
                "classCoupling": None,
                "coupledNamespaces": None,
                "lineCoverage": None,
                "branchCoverage": None,
                "crapScore": None,
            }
        elif m.rule_id == "CA1505":
            ca1505_by_key[key] = m.value
        elif m.rule_id == "CA1506":
            ca1506_list.append(m)
        elif m.rule_id == "CA1501":
            inheritance_list.append(
                {
                    "symbol": m.symbol,
                    "file": m.rel_file,
                    "line": m.start_line,
                    "depth": m.value,
                }
            )

    types_map: dict[tuple[str, int, str], dict[str, Any]] = {}
    other_coupling: list[dict[str, Any]] = []

    for m in ca1506_list:
        key = (m.rel_file, m.start_line, m.symbol)
        if key in members_map:
            members_map[key]["classCoupling"] = m.value
            members_map[key]["coupledNamespaces"] = m.namespaces
        elif is_type_declaration(repo_root, m.rel_file, m.start_line, source_cache):
            types_map[key] = {
                "symbol": m.symbol,
                "file": m.rel_file,
                "line": m.start_line,
                "classCoupling": m.value,
                "coupledNamespaces": m.namespaces,
                "maintainabilityIndex": ca1505_by_key.get(key),
            }
        else:
            other_coupling.append(
                {
                    "symbol": m.symbol,
                    "file": m.rel_file,
                    "line": m.start_line,
                    "classCoupling": m.value,
                    "coupledNamespaces": m.namespaces,
                }
            )

    for key, mi in ca1505_by_key.items():
        if key in members_map:
            members_map[key]["maintainabilityIndex"] = mi
        elif key in types_map:
            types_map[key]["maintainabilityIndex"] = mi

    members = list(members_map.values())
    types = list(types_map.values())

    matched_cov_count = 0
    if cov_by_file:
        for mem in members:
            cov = match_coverage(mem["file"], mem["line"], mem["symbol"], cov_by_file)
            if cov is not None:
                matched_cov_count += 1
                mem["lineCoverage"] = round(cov.line_rate * 100.0, 1)
                if cov.branch_rate is not None:
                    mem["branchCoverage"] = round(cov.branch_rate * 100.0, 1)
                mem["crapScore"] = compute_crap(mem["cyclomaticComplexity"], cov.line_rate)

    cc_vals = sorted(m["cyclomaticComplexity"] for m in members)
    mi_member_vals = [m["maintainabilityIndex"] for m in members if m["maintainabilityIndex"] is not None]
    mi_all_vals = mi_member_vals + [t["maintainabilityIndex"] for t in types if t["maintainabilityIndex"] is not None]
    mc_vals = [m["classCoupling"] for m in members if m["classCoupling"] is not None]
    tc_vals = [t["classCoupling"] for t in types if t["classCoupling"] is not None]
    inh_vals = [i["depth"] for i in inheritance_list]
    crap_vals = [m["crapScore"] for m in members if m["crapScore"] is not None]

    targets = (baseline or {}).get("targets") or {
        "cyclomaticComplexity": 25,
        "maintainabilityIndex": 40,
        "methodCoupling": 40,
    }
    target_cc = int(targets.get("cyclomaticComplexity", 25))
    target_mi = int(targets.get("maintainabilityIndex", 40))
    target_mc = int(targets.get("methodCoupling", 40))

    cc_over_target = sum(1 for m in members if m["cyclomaticComplexity"] > target_cc)
    mi_under_target = sum(
        1
        for m in members
        if m["maintainabilityIndex"] is not None and m["maintainabilityIndex"] < target_mi
    )
    mc_over_target = sum(
        1 for m in members if m["classCoupling"] is not None and m["classCoupling"] > target_mc
    )

    summary = {
        "memberCount": len(members),
        "typeCount": len(types),
        "coverageMatchedMembers": matched_cov_count,
        "maxCyclomaticComplexity": max(cc_vals) if cc_vals else 0,
        "avgCyclomaticComplexity": round(sum(cc_vals) / len(cc_vals), 2) if cc_vals else 0.0,
        "p95CyclomaticComplexity": percentile(cc_vals, 0.95),
        "minMaintainabilityIndex": min(mi_all_vals) if mi_all_vals else 100,
        "avgMaintainabilityIndex": round(sum(mi_member_vals) / len(mi_member_vals), 2) if mi_member_vals else 0.0,
        "maxTypeCoupling": max(tc_vals) if tc_vals else 0,
        "avgTypeCoupling": round(sum(tc_vals) / len(tc_vals), 2) if tc_vals else 0.0,
        "maxMethodCoupling": max(mc_vals) if mc_vals else 0,
        "avgMethodCoupling": round(sum(mc_vals) / len(mc_vals), 2) if mc_vals else 0.0,
        "maxInheritanceDepth": max(inh_vals) if inh_vals else 0,
        "maxCrapScore": max(crap_vals) if crap_vals else None,
        "exceedingTargetCounts": {
            "cyclomaticComplexity": cc_over_target,
            "maintainabilityIndex": mi_under_target,
            "methodCoupling": mc_over_target,
        },
    }

    ratchet = evaluate_ratchet(summary, baseline)

    top_risk_hotspots = sorted(
        [m for m in members if m["crapScore"] is not None],
        key=lambda x: (-x["crapScore"], -x["cyclomaticComplexity"], x["file"], x["line"]),
    )

    return {
        "summary": summary,
        "baseline": baseline,
        "ratchet": ratchet,
        "topRiskHotspots": top_risk_hotspots,
        "members": sorted(members, key=lambda x: (-x["cyclomaticComplexity"], x["file"], x["line"])),
        "types": sorted(types, key=lambda x: (-x["classCoupling"], x["file"], x["line"])),
        "inheritance": sorted(inheritance_list, key=lambda x: (-x["depth"], x["file"], x["line"])),
    }


def evaluate_ratchet(summary: dict[str, Any], baseline: dict[str, Any] | None) -> dict[str, Any]:
    if not baseline:
        return {"passed": True, "violations": [], "tighteningHints": []}

    ceilings = baseline.get("ceilings") or {}
    max_counts = baseline.get("maxExceedingCounts") or {}
    actual_counts = summary["exceedingTargetCounts"]

    violations: list[str] = []
    hints: list[str] = []

    upper_checks = [
        ("maxInheritanceDepth", "Max inheritance depth (CA1501)", summary["maxInheritanceDepth"]),
        ("maxCyclomaticComplexity", "Max cyclomatic complexity (CA1502)", summary["maxCyclomaticComplexity"]),
        ("maxTypeCoupling", "Max type coupling (CA1506 Type)", summary["maxTypeCoupling"]),
        ("maxMethodCoupling", "Max method coupling (CA1506 Method)", summary["maxMethodCoupling"]),
    ]
    for key, label, actual in upper_checks:
        if key in ceilings:
            limit = int(ceilings[key])
            if actual > limit:
                violations.append(f"{label}: {actual} exceeds baseline ceiling {limit}")
            elif actual < limit and key != "maxInheritanceDepth":
                hints.append(f"`ceilings.{key}` can be tightened from {limit} to {actual}")

    if "minMaintainabilityIndex" in ceilings:
        limit = int(ceilings["minMaintainabilityIndex"])
        actual = int(summary["minMaintainabilityIndex"])
        if actual < limit:
            violations.append(f"Min maintainability index (CA1505): {actual} is below baseline floor {limit}")
        elif actual > limit:
            hints.append(f"`ceilings.minMaintainabilityIndex` can be raised from {limit} to {actual}")

    count_checks = [
        ("cyclomaticComplexity", "Members with CC > target", actual_counts["cyclomaticComplexity"]),
        ("maintainabilityIndex", "Members with MI < target", actual_counts["maintainabilityIndex"]),
        ("methodCoupling", "Members with coupling > target", actual_counts["methodCoupling"]),
    ]
    for key, label, actual in count_checks:
        if key in max_counts:
            limit = int(max_counts[key])
            if actual > limit:
                violations.append(f"{label}: {actual} exceeds baseline count {limit}")
            elif actual < limit:
                hints.append(f"`maxExceedingCounts.{key}` can be tightened from {limit} to {actual}")

    return {
        "passed": len(violations) == 0,
        "violations": violations,
        "tighteningHints": hints,
    }


def render_markdown(report: dict[str, Any], top_n: int) -> str:
    s = report["summary"]
    baseline = report.get("baseline") or {}
    ceilings = baseline.get("ceilings") or {}
    targets = baseline.get("targets") or {}
    max_counts = baseline.get("maxExceedingCounts") or {}
    ratchet = report["ratchet"]

    lines: list[str] = ["## Code Complexity Report", ""]

    if ratchet["passed"]:
        lines.append("**Ratchet Status:** PASS")
    else:
        lines.append("**Ratchet Status:** FAIL")
        lines.append("")
        for v in ratchet["violations"]:
            lines.append(f"- {v}")

    lines.extend(
        [
            "",
            f"Analyzed **{s['memberCount']}** members and **{s['typeCount']}** types"
            + (
                f" (coverage matched for **{s['coverageMatchedMembers']}** members)."
                if s["coverageMatchedMembers"]
                else "."
            ),
            "",
            "| Metric | Current | Avg / P95 | Target | Baseline Limit | Exceeding Target (Max) |",
            "|---|---:|---:|---:|---:|---:|",
        ]
    )

    exc = s["exceedingTargetCounts"]
    cc_limit = ceilings.get("maxCyclomaticComplexity", "-")
    mi_limit = ceilings.get("minMaintainabilityIndex", "-")
    tc_limit = ceilings.get("maxTypeCoupling", "-")
    mc_limit = ceilings.get("maxMethodCoupling", "-")
    inh_limit = ceilings.get("maxInheritanceDepth", "-")

    lines.append(
        f"| Cyclomatic Complexity (`CA1502`) | max **{s['maxCyclomaticComplexity']}** | "
        f"{s['avgCyclomaticComplexity']} / P95 {s['p95CyclomaticComplexity']} | "
        f"<= {targets.get('cyclomaticComplexity', 25)} | <= {cc_limit} | "
        f"**{exc['cyclomaticComplexity']}** ({max_counts.get('cyclomaticComplexity', '-')}) |"
    )
    lines.append(
        f"| Maintainability Index (`CA1505`) | min **{s['minMaintainabilityIndex']}** | "
        f"avg {s['avgMaintainabilityIndex']} | "
        f">= {targets.get('maintainabilityIndex', 40)} | >= {mi_limit} | "
        f"**{exc['maintainabilityIndex']}** ({max_counts.get('maintainabilityIndex', '-')}) |"
    )
    lines.append(
        f"| Class Coupling — Method (`CA1506`) | max **{s['maxMethodCoupling']}** | "
        f"avg {s['avgMethodCoupling']} | "
        f"<= {targets.get('methodCoupling', 40)} | <= {mc_limit} | "
        f"**{exc['methodCoupling']}** ({max_counts.get('methodCoupling', '-')}) |"
    )
    lines.append(
        f"| Class Coupling — Type (`CA1506`) | max **{s['maxTypeCoupling']}** | "
        f"avg {s['avgTypeCoupling']} | <= 95 | <= {tc_limit} | - |"
    )
    lines.append(
        f"| Inheritance Depth (`CA1501`) | max **{s['maxInheritanceDepth']}** | "
        f"- | <= 4 | <= {inh_limit} | - |"
    )

    hotspots = report["topRiskHotspots"][:top_n]
    if hotspots:
        lines.extend(
            [
                "",
                f"### Top {len(hotspots)} Risk Hotspots (CRAP Score)",
                "",
                "> Note: Unit tests exclude `Category=Database` and `Category=Integration`, so DB-bound command methods show low unit coverage and higher CRAP scores.",
                "",
                "| # | Symbol | Location | CC | MI | Line Cov | CRAP |",
                "|---:|---|---|---:|---:|---:|---:|",
            ]
        )
        for idx, m in enumerate(hotspots, 1):
            mi_str = str(m["maintainabilityIndex"]) if m["maintainabilityIndex"] is not None else "-"
            cov_str = f"{m['lineCoverage']:.1f}%" if m["lineCoverage"] is not None else "-"
            lines.append(
                f"| {idx} | `{m['symbol']}` | `{m['file']}:{m['line']}` | "
                f"{m['cyclomaticComplexity']} | {mi_str} | {cov_str} | **{m['crapScore']:.1f}** |"
            )

    top_cc = report["members"][:top_n]
    if top_cc:
        lines.extend(
            [
                "",
                f"### Top {len(top_cc)} Cyclomatic Complexity (`CA1502`)",
                "",
                "| # | Symbol | Location | CC | MI | Coupling |",
                "|---:|---|---|---:|---:|---:|",
            ]
        )
        for idx, m in enumerate(top_cc, 1):
            mi_str = str(m["maintainabilityIndex"]) if m["maintainabilityIndex"] is not None else "-"
            cp_str = str(m["classCoupling"]) if m["classCoupling"] is not None else "-"
            lines.append(
                f"| {idx} | `{m['symbol']}` | `{m['file']}:{m['line']}` | "
                f"**{m['cyclomaticComplexity']}** | {mi_str} | {cp_str} |"
            )

    low_mi = sorted(
        [m for m in report["members"] if m["maintainabilityIndex"] is not None],
        key=lambda x: (x["maintainabilityIndex"], -x["cyclomaticComplexity"], x["file"], x["line"]),
    )[:top_n]
    if low_mi:
        lines.extend(
            [
                "",
                f"### Lowest {len(low_mi)} Maintainability Index (`CA1505`)",
                "",
                "| # | Symbol | Location | MI | CC | Coupling |",
                "|---:|---|---|---:|---:|---:|",
            ]
        )
        for idx, m in enumerate(low_mi, 1):
            cp_str = str(m["classCoupling"]) if m["classCoupling"] is not None else "-"
            lines.append(
                f"| {idx} | `{m['symbol']}` | `{m['file']}:{m['line']}` | "
                f"**{m['maintainabilityIndex']}** | {m['cyclomaticComplexity']} | {cp_str} |"
            )

    coupling_n = min(10, top_n)
    top_types = report["types"][:coupling_n]
    top_methods = sorted(
        [m for m in report["members"] if m["classCoupling"] is not None],
        key=lambda x: (-x["classCoupling"], -x["cyclomaticComplexity"], x["file"], x["line"]),
    )[:coupling_n]

    if top_types or top_methods:
        lines.extend(["", "### Highest Class Coupling (`CA1506`)"])
        if top_types:
            lines.extend(
                [
                    "",
                    f"#### Top {len(top_types)} Types",
                    "",
                    "| # | Type | Location | Coupled Types | Namespaces | MI |",
                    "|---:|---|---|---:|---:|---:|",
                ]
            )
            for idx, t in enumerate(top_types, 1):
                ns_str = str(t["coupledNamespaces"]) if t["coupledNamespaces"] is not None else "-"
                mi_str = str(t["maintainabilityIndex"]) if t["maintainabilityIndex"] is not None else "-"
                lines.append(
                    f"| {idx} | `{t['symbol']}` | `{t['file']}:{t['line']}` | "
                    f"**{t['classCoupling']}** | {ns_str} | {mi_str} |"
                )
        if top_methods:
            lines.extend(
                [
                    "",
                    f"#### Top {len(top_methods)} Methods",
                    "",
                    "| # | Method | Location | Coupled Types | Namespaces | CC |",
                    "|---:|---|---|---:|---:|---:|",
                ]
            )
            for idx, m in enumerate(top_methods, 1):
                ns_str = str(m["coupledNamespaces"]) if m["coupledNamespaces"] is not None else "-"
                lines.append(
                    f"| {idx} | `{m['symbol']}` | `{m['file']}:{m['line']}` | "
                    f"**{m['classCoupling']}** | {ns_str} | {m['cyclomaticComplexity']} |"
                )

    if ratchet["tighteningHints"]:
        lines.extend(
            [
                "",
                "<details>",
                "<summary>Ratchet tightening opportunities (metrics improved below baseline)</summary>",
                "",
            ]
        )
        for hint in ratchet["tighteningHints"]:
            lines.append(f"- {hint}")
        lines.extend(["", "</details>"])

    lines.append("")
    return "\n".join(lines)


def main() -> int:
    parser = argparse.ArgumentParser(
        description="Generate complexity/CRAP reports from Roslyn SARIF + Coverlet Cobertura and check ratchet."
    )
    parser.add_argument("--sarif", required=True, help="Path to Roslyn ErrorLog SARIF file.")
    parser.add_argument("--cobertura", help="Glob or path to Coverlet Cobertura coverage XML.")
    parser.add_argument("--repo-root", default=".", help="Repository root directory (default: .).")
    parser.add_argument("--baseline", help="Path to complexity-baseline.json.")
    parser.add_argument("--markdown-out", help="Output path for Markdown summary report.")
    parser.add_argument("--json-out", help="Output path for JSON metrics report.")
    parser.add_argument("--top", type=int, default=15, help="Rows per hotspot table (default: 15).")
    parser.add_argument(
        "--check-ratchet",
        action="store_true",
        help="Exit with code 1 if any baseline ceiling or exceeding count is breached.",
    )
    args = parser.parse_args()

    repo_root = Path(args.repo_root).resolve()
    sarif_path = Path(args.sarif)
    if not sarif_path.is_file():
        print(f"ERROR: SARIF file not found: {sarif_path}", file=sys.stderr)
        return 2

    baseline: dict[str, Any] | None = None
    if args.baseline:
        baseline = json.loads(Path(args.baseline).read_text(encoding="utf-8-sig"))

    raw_metrics = parse_sarif(sarif_path, repo_root)
    cov_by_file = parse_cobertura(args.cobertura, repo_root) if args.cobertura else {}

    report = assemble_report(raw_metrics, cov_by_file, repo_root, baseline)
    markdown = render_markdown(report, args.top)

    if args.markdown_out:
        md_path = Path(args.markdown_out)
        md_path.parent.mkdir(parents=True, exist_ok=True)
        md_path.write_text(markdown, encoding="utf-8", newline="\n")

    if args.json_out:
        json_path = Path(args.json_out)
        json_path.parent.mkdir(parents=True, exist_ok=True)
        json_path.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8", newline="\n")

    s = report["summary"]
    print(
        f"Complexity metrics: members={s['memberCount']}, types={s['typeCount']}, "
        f"maxCC={s['maxCyclomaticComplexity']}, minMI={s['minMaintainabilityIndex']}, "
        f"maxTypeCoupling={s['maxTypeCoupling']}, maxMethodCoupling={s['maxMethodCoupling']}, "
        f"maxInheritance={s['maxInheritanceDepth']}"
    )

    if not report["ratchet"]["passed"]:
        for v in report["ratchet"]["violations"]:
            print(f"RATCHET VIOLATION: {v}", file=sys.stderr)
        if args.check_ratchet:
            return 1

    return 0


if __name__ == "__main__":
    sys.exit(main())
