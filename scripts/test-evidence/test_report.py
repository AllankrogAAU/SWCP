"""Per-module test results and logic-only coverage for the test evidence.

Reads the result files written by run-tests-linux.sh and writes one Markdown report:

* tests passed / failed / skipped per module and per test class (TRX from dotnet test,
  JUnit XML from pytest);
* line and branch coverage per component, both for all instrumented code and for our own
  logic only (generated code, start-up code, migrations and the tests themselves excluded);
* per-file branch coverage of our own logic, most uncovered branches first.

Standard library only. Example:

    python3 scripts/test-evidence/test_report.py \
        --trx TestResults/x/dotnet/dotnet-tests.trx \
        --junit "C-Sandbox Worker=TestResults/x/csandbox-tests.xml" \
        --opencover TestResults/x/dotnet/<guid>/coverage.opencover.xml \
        --cobertura "C-Sandbox Worker=TestResults/x/csandbox-coverage.xml" \
        --out TestResults/x/test-report.md
"""

from __future__ import annotations

import argparse
import re
import xml.etree.ElementTree as ET
from collections import defaultdict
from dataclasses import dataclass, field
from pathlib import Path

# Code whose behaviour is that of a framework rather than our own logic (see Appendix D).
EXCLUDED_PATTERNS = [
    re.compile(r"/obj/"),                 # build-time generated code (OpenAPI source generator)
    re.compile(r"/Migrations/"),          # EF Core migrations
    re.compile(r"/Program\.cs$"),         # start-up and dependency injection
    re.compile(r"/DevUserSeeder\.cs$"),   # development seed data
    re.compile(r"(^|/)tests?/"),          # the Python tests themselves
    re.compile(r"(^|/)test_[^/]*\.py$"),
    re.compile(r"(^|/)conftest\.py$"),
]

OPENCOVER_COMPONENTS = {
    "coreApi": "Core API",
    "llmWorker": "LLM Worker",
    "SWCP.Contracts": "Contracts",
    "api": "API Gateway",
}


def norm(path: str) -> str:
    return path.replace("\\", "/")


def is_excluded(path: str) -> bool:
    # Match only the part inside apps/, so the checkout location (e.g. /home/test/...) is ignored.
    p = "/" + short(path)
    return any(rx.search(p) for rx in EXCLUDED_PATTERNS)


def short(path: str) -> str:
    p = norm(path)
    return p.split("/apps/", 1)[1] if "/apps/" in p else p


def pct(covered: int, total: int) -> str:
    return f"{100.0 * covered / total:.1f}%" if total else "n/a"


# --------------------------------------------------------------------------- test results

@dataclass
class Counts:
    passed: int = 0
    failed: int = 0
    skipped: int = 0
    failures: list[str] = field(default_factory=list)

    @property
    def total(self) -> int:
        return self.passed + self.failed + self.skipped

    def add(self, other: "Counts") -> None:
        self.passed += other.passed
        self.failed += other.failed
        self.skipped += other.skipped
        self.failures += other.failures


def strip_ns(root: ET.Element) -> None:
    for el in root.iter():
        if "}" in el.tag:
            el.tag = el.tag.split("}", 1)[1]


def read_trx(path: Path) -> dict[str, dict[str, Counts]]:
    """module -> class -> counts. Module = folder of the test (Unit, Integration, ...)."""
    root = ET.parse(path).getroot()
    strip_ns(root)
    class_of: dict[str, str] = {}
    for test in root.iter("UnitTest"):
        method = test.find("TestMethod")
        if method is not None:
            class_of[test.get("id", "")] = method.get("className", "?")

    result: dict[str, dict[str, Counts]] = defaultdict(lambda: defaultdict(Counts))
    for r in root.iter("UnitTestResult"):
        full = class_of.get(r.get("testId", ""), "?")
        parts = full.split(".")
        module = ".NET " + (parts[-2] if len(parts) >= 2 else "tests")
        cls = parts[-1]
        c = result[module][cls]
        outcome = r.get("outcome", "")
        if outcome == "Passed":
            c.passed += 1
        elif outcome in ("Failed", "Error", "Timeout", "Aborted"):
            c.failed += 1
            c.failures.append(r.get("testName", "?"))
        else:  # NotExecuted, Inconclusive, ...
            c.skipped += 1
    return result


def read_junit(module: str, path: Path) -> dict[str, dict[str, Counts]]:
    root = ET.parse(path).getroot()
    result: dict[str, dict[str, Counts]] = defaultdict(lambda: defaultdict(Counts))
    for case in root.iter("testcase"):
        cls = case.get("classname", "?").split(".")[-1]
        c = result[module][cls]
        if case.find("failure") is not None or case.find("error") is not None:
            c.failed += 1
            c.failures.append(case.get("name", "?"))
        elif case.find("skipped") is not None:
            c.skipped += 1
        else:
            c.passed += 1
    return result


def results_section(all_results: dict[str, dict[str, Counts]]) -> list[str]:
    out = ["## Test results per module", "",
           "| Module | Passed | Failed | Skipped | Total | Status |",
           "|---|---:|---:|---:|---:|---|"]
    grand = Counts()
    for module in sorted(all_results):
        m = Counts()
        for c in all_results[module].values():
            m.add(c)
        grand.add(m)
        status = "FAIL" if m.failed else ("PASS" if m.passed else "SKIPPED")
        out.append(f"| {module} | {m.passed} | {m.failed} | {m.skipped} | {m.total} | {status} |")
    out.append(f"| **Total** | **{grand.passed}** | **{grand.failed}** | **{grand.skipped}** | **{grand.total}** | "
               f"**{'FAIL' if grand.failed else 'PASS'}** |")
    out.append("")

    out += ["## Test results per class", ""]
    for module in sorted(all_results):
        out += [f"### {module}", "", "| Class | Passed | Failed | Skipped |", "|---|---:|---:|---:|"]
        for cls in sorted(all_results[module]):
            c = all_results[module][cls]
            out.append(f"| `{cls}` | {c.passed} | {c.failed} | {c.skipped} |")
        out.append("")

    failures = [(m, cls, name) for m in sorted(all_results) for cls, c in sorted(all_results[m].items())
                for name in c.failures]
    if failures:
        out += ["### Failed tests", ""]
        out += [f"- {m} / `{cls}`: `{name}`" for m, cls, name in failures]
        out.append("")
    return out


# --------------------------------------------------------------------------- coverage

@dataclass
class Cov:
    lines: int = 0
    lines_hit: int = 0
    branches: int = 0
    branches_hit: int = 0

    def add(self, o: "Cov") -> None:
        self.lines += o.lines
        self.lines_hit += o.lines_hit
        self.branches += o.branches
        self.branches_hit += o.branches_hit


def read_opencover(path: Path) -> dict[str, dict[str, Cov]]:
    """component -> file -> coverage. Lines and branches are de-duplicated per file/line."""
    root = ET.parse(path).getroot()
    lines: dict[tuple[str, str], dict[int, bool]] = defaultdict(dict)
    branches: dict[tuple[str, str], dict[tuple, bool]] = defaultdict(dict)
    for module in root.iter("Module"):
        if module.get("skippedDueTo"):
            continue
        name = (module.findtext("ModuleName") or "").strip()
        component = OPENCOVER_COMPONENTS.get(name)
        if component is None:
            continue
        files = {f.get("uid"): f.get("fullPath", "") for f in module.iter("File")}
        for sp in module.iter("SequencePoint"):
            f = files.get(sp.get("fileid"))
            if not f:
                continue
            key = (component, f)
            ln = int(sp.get("sl", "0"))
            lines[key][ln] = lines[key].get(ln, False) or int(sp.get("vc", "0")) > 0
        for bp in module.iter("BranchPoint"):
            f = files.get(bp.get("fileid"))
            if not f:
                continue
            key = (component, f)
            bid = (bp.get("sl"), bp.get("offset"), bp.get("offsetend"), bp.get("path"), bp.get("ordinal"))
            branches[key][bid] = branches[key].get(bid, False) or int(bp.get("vc", "0")) > 0

    result: dict[str, dict[str, Cov]] = defaultdict(dict)
    for key in set(lines) | set(branches):
        component, f = key
        ls, bs = lines.get(key, {}), branches.get(key, {})
        result[component][f] = Cov(len(ls), sum(ls.values()), len(bs), sum(bs.values()))
    return result


def read_cobertura(component: str, path: Path) -> dict[str, dict[str, Cov]]:
    root = ET.parse(path).getroot()
    result: dict[str, dict[str, Cov]] = defaultdict(dict)
    for cls in root.iter("class"):
        f = cls.get("filename", "")
        cov = result[component].setdefault(f, Cov())
        for line in cls.iter("line"):
            cov.lines += 1
            hits = int(line.get("hits", "0"))
            cov.lines_hit += hits > 0
            if line.get("branch") == "true":
                m = re.search(r"\((\d+)/(\d+)\)", line.get("condition-coverage", ""))
                if m:
                    cov.branches_hit += int(m.group(1))
                    cov.branches += int(m.group(2))
    return result


def coverage_section(cov: dict[str, dict[str, Cov]], top: int) -> list[str]:
    out = ["## Coverage per component", "",
           "*Logic only* excludes generated code (`obj/`), `Program.cs`, `DevUserSeeder.cs`, "
           "migrations and the Python tests themselves. These are the figures for Appendix D.", "",
           "| Component | Lines (all) | Branches (all) | Lines (logic only) | Branches (logic only) | Branches covered (logic only) |",
           "|---|---:|---:|---:|---:|---:|"]
    for component in sorted(cov):
        all_, logic = Cov(), Cov()
        for f, c in cov[component].items():
            all_.add(c)
            if not is_excluded(f):
                logic.add(c)
        out.append(
            f"| {component} | {pct(all_.lines_hit, all_.lines)} | {pct(all_.branches_hit, all_.branches)} "
            f"| {pct(logic.lines_hit, logic.lines)} | {pct(logic.branches_hit, logic.branches)} "
            f"| {logic.branches_hit} / {logic.branches} |")
    out.append("")

    out += [f"## Files with the most uncovered branches (logic only, top {top} per component)", ""]
    for component in sorted(cov):
        rows = [(c.branches - c.branches_hit, f, c) for f, c in cov[component].items()
                if not is_excluded(f) and c.branches]
        rows.sort(key=lambda r: (-r[0], r[1]))
        if not rows:
            continue
        out += [f"### {component}", "", "| File | Branches covered | Branch coverage | Line coverage |",
                "|---|---:|---:|---:|"]
        for _, f, c in rows[:top]:
            out.append(f"| `{short(f)}` | {c.branches_hit} / {c.branches} | {pct(c.branches_hit, c.branches)} "
                       f"| {pct(c.lines_hit, c.lines)} |")
        out.append("")
    return out


# --------------------------------------------------------------------------- main

def named(value: str) -> tuple[str, Path]:
    if "=" not in value:
        raise argparse.ArgumentTypeError("expected NAME=PATH")
    name, path = value.split("=", 1)
    return name, Path(path)


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--trx", type=Path, action="append", default=[], help="TRX file from dotnet test")
    ap.add_argument("--junit", type=named, action="append", default=[], help="MODULE=junit.xml from pytest")
    ap.add_argument("--opencover", type=Path, help="OpenCover XML from coverlet")
    ap.add_argument("--cobertura", type=named, action="append", default=[], help="COMPONENT=coverage.xml")
    ap.add_argument("--header", type=Path, help="Markdown file prepended to the report")
    ap.add_argument("--top", type=int, default=10)
    ap.add_argument("--out", type=Path, required=True)
    args = ap.parse_args()

    results: dict[str, dict[str, Counts]] = defaultdict(lambda: defaultdict(Counts))
    for trx in args.trx:
        if trx.is_file():
            for m, classes in read_trx(trx).items():
                for cls, c in classes.items():
                    results[m][cls].add(c)
    for module, path in args.junit:
        if path.is_file():
            for m, classes in read_junit(module, path).items():
                for cls, c in classes.items():
                    results[m][cls].add(c)

    coverage: dict[str, dict[str, Cov]] = defaultdict(dict)
    if args.opencover and args.opencover.is_file():
        for comp, files in read_opencover(args.opencover).items():
            coverage[comp].update(files)
    for comp, path in args.cobertura:
        if path.is_file():
            for c, files in read_cobertura(comp, path).items():
                coverage[c].update(files)

    out = ["# SWCP test and coverage report", ""]
    if args.header and args.header.is_file():
        out += [args.header.read_text(encoding="utf-8").rstrip(), ""]
    out += results_section(results) if results else ["_No test result files found._", ""]
    out += coverage_section(coverage, args.top) if coverage else ["_No coverage files found._", ""]

    args.out.write_text("\n".join(out) + "\n", encoding="utf-8")
    print("\n".join(out[: out.index("## Test results per class")] if "## Test results per class" in out else out))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
