"""Branch-coverage summary for the white-box components.

Reads an OpenCover report (Core API + LLM Worker, produced by `dotnet test`) and a
Cobertura report (C-Sandbox Worker, produced by `pytest --cov --cov-branch`) and writes a
Markdown summary with:

* line/branch coverage per component;
* branch coverage for the classes/modules behind the tested pipeline behaviour;
* the source lines that still have uncovered branches in those classes, so the group can
  propose focused tests (Appendix D asks for measurement, not a threshold).

Standard library only. Example:

    python scripts/test-evidence/coverage_summary.py \
        --opencover path/to/coverage.opencover.xml \
        --cobertura apps/cSandbox/coverage.xml \
        --out coverage-summary.md
"""

from __future__ import annotations

import argparse
import re
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict
from dataclasses import dataclass, field
from pathlib import Path

# .NET assemblies reported as components (OpenCover ModuleName -> label).
DOTNET_COMPONENTS = {
    "coreApi": "Core API",
    "llmWorker": "LLM Worker",
}

# Classes behind the tested pipeline behaviour. Matched against the outer class full name.
DOTNET_FOCUS = {
    "coreApi.Endpoints.SubmissionEndpoints": "API validation and actions",
    "coreApi.Services.SandboxResultConsumer": "Sandbox result handling",
    "coreApi.Services.SandboxErrorClassifier": "Outcome classification",
    "coreApi.Services.SubmissionPromptBuilder": "Findings sent to the model",
    "coreApi.Services.RoutingResultConsumer": "Backend routing",
    "coreApi.Services.LlmResultConsumer": "LLM result handling",
    "coreApi.Services.NatsTaskPublisher": "Task publishing",
    "coreApi.Services.SubmissionReconciler": "Stranded-work recovery",
    "coreApi.Services.SubmissionProgressConsumer": "Progress events",
    "llmWorker.Services.LlmTaskProcessor": "LLM provider errors",
    "llmWorker.Worker": "LLM retry / dead-letter",
}

# Sandbox modules behind the tested behaviour (paths relative to apps/cSandbox).
PYTHON_FOCUS = {
    "worker.py": "Sandbox worker messaging",
    "sandbox/runsc_oci.py": "Sandbox containment / execution",
    "sandbox/report.py": "Sandbox outcomes",
    "evaluation/evaluator.py": "Compile / run / test evaluation",
    "contracts.py": "Sandbox task/result contract",
}

PYTHON_EXCLUDE = re.compile(r"(^|[\\/])(tests?|__pycache__)([\\/]|$)|(^|[\\/])test_[^\\/]*\.py$|conftest\.py$")


@dataclass
class Counts:
    lines_total: int = 0
    lines_hit: int = 0
    branches_total: int = 0
    branches_hit: int = 0
    uncovered_branch_lines: dict[str, set[int]] = field(default_factory=lambda: defaultdict(set))

    def add(self, other: "Counts") -> None:
        self.lines_total += other.lines_total
        self.lines_hit += other.lines_hit
        self.branches_total += other.branches_total
        self.branches_hit += other.branches_hit
        for path, lines in other.uncovered_branch_lines.items():
            self.uncovered_branch_lines[path].update(lines)


def pct(hit: int, total: int) -> str:
    return "n/a" if total == 0 else f"{100.0 * hit / total:.1f}%"


def outer_class(full_name: str) -> str:
    # Compiler-generated async/lambda classes look like "Ns.Type/<Method>d__5".
    return full_name.split("/")[0].split("+")[0]


def parse_opencover(path: Path) -> tuple[dict[str, Counts], dict[str, Counts]]:
    root = ET.parse(path).getroot()
    modules: dict[str, Counts] = {}
    classes: dict[str, Counts] = defaultdict(Counts)

    for module in root.iter("Module"):
        name = module.findtext("ModuleName") or ""
        if name not in DOTNET_COMPONENTS or module.get("skippedDueTo"):
            continue
        files = {f.get("uid"): f.get("fullPath", "") for f in module.iter("File")}
        module_counts = modules.setdefault(name, Counts())

        for cls in module.iter("Class"):
            class_name = outer_class(cls.findtext("FullName") or "")
            counts = Counts()
            for method in cls.iter("Method"):
                file_ref = method.find("FileRef")
                file_path = files.get(file_ref.get("uid"), "") if file_ref is not None else ""
                for sp in method.iter("SequencePoint"):
                    counts.lines_total += 1
                    counts.lines_hit += int(sp.get("vc", "0")) > 0
                for bp in method.iter("BranchPoint"):
                    counts.branches_total += 1
                    if int(bp.get("vc", "0")) > 0:
                        counts.branches_hit += 1
                    elif bp.get("sl"):
                        counts.uncovered_branch_lines[file_path].add(int(bp.get("sl")))
            module_counts.add(counts)
            classes[class_name].add(counts)

    return modules, classes


def parse_cobertura(path: Path) -> tuple[Counts, dict[str, Counts]]:
    root = ET.parse(path).getroot()
    total = Counts()
    files: dict[str, Counts] = defaultdict(Counts)

    for cls in root.iter("class"):
        filename = cls.get("filename", "")
        if PYTHON_EXCLUDE.search(filename):
            continue
        counts = Counts()
        for line in cls.iter("line"):
            counts.lines_total += 1
            hits = int(line.get("hits", "0"))
            counts.lines_hit += hits > 0
            if line.get("branch") == "true":
                match = re.search(r"\((\d+)/(\d+)\)", line.get("condition-coverage", ""))
                if match:
                    covered, possible = int(match.group(1)), int(match.group(2))
                    counts.branches_hit += covered
                    counts.branches_total += possible
                    if covered < possible:
                        counts.uncovered_branch_lines[filename].add(int(line.get("number", "0")))
        files[filename.replace("\\", "/")].add(counts)
        total.add(counts)

    return total, files


def compress(lines: set[int]) -> str:
    """Render {3,4,5,9} as '3-5, 9'."""
    ordered = sorted(lines)
    ranges: list[str] = []
    start = prev = ordered[0]
    for value in ordered[1:]:
        if value == prev + 1:
            prev = value
            continue
        ranges.append(f"{start}" if start == prev else f"{start}-{prev}")
        start = prev = value
    ranges.append(f"{start}" if start == prev else f"{start}-{prev}")
    return ", ".join(ranges)


def short_path(path: str) -> str:
    normalized = path.replace("\\", "/")
    marker = "/apps/"
    return "apps/" + normalized.split(marker, 1)[1] if marker in normalized else normalized


def render(
    dotnet: tuple[dict[str, Counts], dict[str, Counts]] | None,
    python: tuple[Counts, dict[str, Counts]] | None,
    sources: list[str],
) -> str:
    out: list[str] = ["# Branch-coverage summary", ""]
    out.append("Measured with: " + "; ".join(sources))
    out.append("")
    out.append("Appendix D specifies measurement only; no numeric threshold applies.")
    out.append("")
    out.append("## Components")
    out.append("")
    out.append("| Component | Lines | Branches |")
    out.append("|---|---|---|")
    if dotnet:
        modules, _ = dotnet
        for key, label in DOTNET_COMPONENTS.items():
            c = modules.get(key)
            if c is None:
                out.append(f"| {label} | not in report | not in report |")
            else:
                out.append(
                    f"| {label} | {pct(c.lines_hit, c.lines_total)} ({c.lines_hit}/{c.lines_total}) "
                    f"| {pct(c.branches_hit, c.branches_total)} ({c.branches_hit}/{c.branches_total}) |")
    if python:
        c, _ = python
        out.append(
            f"| C-Sandbox Worker | {pct(c.lines_hit, c.lines_total)} ({c.lines_hit}/{c.lines_total}) "
            f"| {pct(c.branches_hit, c.branches_total)} ({c.branches_hit}/{c.branches_total}) |")
    out.append("")

    focus_rows: list[tuple[str, str, Counts]] = []
    if dotnet:
        _, classes = dotnet
        for name, area in DOTNET_FOCUS.items():
            if name in classes:
                focus_rows.append((name, area, classes[name]))
    if python:
        _, files = python
        for name, area in PYTHON_FOCUS.items():
            match = next((c for path, c in files.items() if path == name or path.endswith("/" + name)), None)
            if match is not None:
                focus_rows.append((f"cSandbox/{name}", area, match))

    out.append("## Classes behind the tested pipeline behaviour")
    out.append("")
    out.append("| Class / module | Area | Branches | Lines with an uncovered branch |")
    out.append("|---|---|---|---|")
    for name, area, c in sorted(focus_rows, key=lambda row: (row[2].branches_hit / row[2].branches_total) if row[2].branches_total else 1.0):
        uncovered = sum(len(v) for v in c.uncovered_branch_lines.values())
        out.append(f"| `{name}` | {area} | {pct(c.branches_hit, c.branches_total)} ({c.branches_hit}/{c.branches_total}) | {uncovered} |")
    out.append("")

    out.append("## Uncovered branch locations")
    out.append("")
    out.append("Use these to propose focused tests for important behaviour, not to raise the percentage.")
    out.append("")
    for name, area, c in focus_rows:
        if not c.uncovered_branch_lines:
            continue
        out.append(f"### `{name}` ({area})")
        out.append("")
        for path, lines in sorted(c.uncovered_branch_lines.items()):
            if lines:
                out.append(f"- `{short_path(path) or name}`: lines {compress(lines)}")
        out.append("")

    return "\n".join(out)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--opencover", type=Path, help="OpenCover XML from dotnet test (Core API + LLM Worker).")
    parser.add_argument("--cobertura", type=Path, help="Cobertura XML from pytest --cov-branch (C-Sandbox Worker).")
    parser.add_argument("--out", type=Path, help="Write the Markdown summary here (also printed to stdout).")
    args = parser.parse_args()

    if not args.opencover and not args.cobertura:
        parser.error("Provide --opencover and/or --cobertura.")

    sources: list[str] = []
    dotnet = python = None
    if args.opencover:
        dotnet = parse_opencover(args.opencover)
        sources.append(f"OpenCover `{args.opencover.name}`")
    if args.cobertura:
        root = ET.parse(args.cobertura).getroot()
        if root.get("branches-valid", "0") == "0":
            print("warning: Cobertura report has no branch data; run pytest with --cov-branch.", file=sys.stderr)
        python = parse_cobertura(args.cobertura)
        sources.append(f"Cobertura `{args.cobertura.name}`")

    report = render(dotnet, python, sources)
    print(report)
    if args.out:
        args.out.parent.mkdir(parents=True, exist_ok=True)
        args.out.write_text(report + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
