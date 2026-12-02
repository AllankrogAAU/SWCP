"""C source code workload loader backed by data/submissions.sqlite (11k dataset)."""

from __future__ import annotations

import random
import sqlite3
from functools import lru_cache
from pathlib import Path
from typing import Any, Mapping

DATASET_PATH = Path(__file__).resolve().parent.parent / "data" / "submissions.sqlite"

STANDALONE_FALLBACK_ASSIGNMENT = "01. Hello, kursus (L1)"

# Default stresstest distribution across all 14 fine-grained categories:
#   40% correct
#   20% compile errors  (12% syntax, 4% undeclared, 4% type)
#   20% logic errors    (5% branch_condition, 4% wrong_constant_or_init, 4% early_return,
#                        3% arithmetic_operator, 2% loop_boundary, 2% missing_statement)
#   10% pointer errors  (8% null_pointer_deref, 2% null_struct_pointer_deref)
#   10% infinite loops  (8% infinite_loop_unconditional, 2% infinite_loop_condition_bug)
DEFAULT_WORKLOAD_WEIGHTS: dict[str, float] = {
    "correct": 0.40,
    "compile_syntax_error": 0.12,
    "compile_undeclared_error": 0.04,
    "compile_type_error": 0.04,
    "branch_condition_error": 0.05,
    "wrong_constant_or_init_error": 0.04,
    "early_return_error": 0.04,
    "arithmetic_operator_error": 0.03,
    "loop_boundary_error": 0.02,
    "missing_statement_error": 0.02,
    "null_pointer_deref": 0.08,
    "null_struct_pointer_deref": 0.02,
    "infinite_loop_unconditional": 0.08,
    "infinite_loop_condition_bug": 0.02,
}

# Coarse/legacy aliases mapped to representative fine-grained categories
CATEGORY_ALIASES: dict[str, tuple[str, ...]] = {
    "pass": ("correct",),
    "compile_error": ("compile_syntax_error", "compile_undeclared_error", "compile_type_error"),
    "pointer_error": ("null_pointer_deref", "null_struct_pointer_deref"),
    "runtime_error": ("null_pointer_deref", "null_struct_pointer_deref"),
    "infinite_loop": ("infinite_loop_unconditional", "infinite_loop_condition_bug"),
    "logic_error": (
        "branch_condition_error",
        "wrong_constant_or_init_error",
        "early_return_error",
        "arithmetic_operator_error",
        "loop_boundary_error",
        "missing_statement_error",
    ),
}


@lru_cache(maxsize=1)
def _load_dataset_by_category() -> dict[str, tuple[dict[str, Any], ...]]:
    """Load and index the SQLite submission dataset by fine-grained category."""
    if not DATASET_PATH.is_file():
        raise FileNotFoundError(
            f"Benchmark submission dataset not found at {DATASET_PATH}"
        )

    by_category: dict[str, list[dict[str, Any]]] = {}
    with sqlite3.connect(DATASET_PATH) as conn:
        conn.row_factory = sqlite3.Row
        rows = conn.execute(
            "SELECT record_id, assignment_title, category, source_code, standard_input "
            "FROM submissions"
        ).fetchall()

    for row in rows:
        cat = str(row["category"] or "").strip()
        if not cat:
            continue
        by_category.setdefault(cat, []).append(
            {
                "recordId": row["record_id"],
                "assignmentTitle": row["assignment_title"],
                "category": cat,
                "sourceCode": row["source_code"],
                "standardInput": row["standard_input"] or "",
            }
        )

    if not by_category:
        raise RuntimeError(f"Dataset at {DATASET_PATH} contained no valid records.")
    return {cat: tuple(records) for cat, records in by_category.items()}


@lru_cache(maxsize=8)
def _get_cached_pools(
    available_titles: frozenset[str] | None,
) -> dict[str, tuple[dict[str, Any], ...]]:
    """Pre-filter and cache per-category submission pools once per assignment set."""
    by_category = _load_dataset_by_category()
    if available_titles is None:
        return by_category

    # Check if any dataset assignment exists in the target API
    has_dataset_assignments = any(
        r.get("assignmentTitle") in available_titles
        for pool in by_category.values()
        for r in pool
    )

    if has_dataset_assignments:
        filtered: dict[str, tuple[dict[str, Any], ...]] = {}
        for cat, pool in by_category.items():
            matched = tuple(r for r in pool if r.get("assignmentTitle") in available_titles)
            if matched:
                filtered[cat] = matched
        if filtered:
            return filtered

    # Fallback: standalone main() submissions from 01. Hello, kursus (L1)
    standalone_pools: dict[str, tuple[dict[str, Any], ...]] = {}
    for cat, pool in by_category.items():
        standalone = tuple(
            r for r in pool if r.get("assignmentTitle") == STANDALONE_FALLBACK_ASSIGNMENT
        )
        if standalone:
            standalone_pools[cat] = standalone

    # Map any subcategory missing from standalone 01 to a standalone logic/correct pool
    fallback_pool = (
        standalone_pools.get("early_return_error")
        or standalone_pools.get("wrong_constant_or_init_error")
        or standalone_pools.get("loop_boundary_error")
        or standalone_pools.get("correct")
        or next(iter(by_category.values()))
    )
    for cat in by_category:
        if cat not in standalone_pools:
            standalone_pools[cat] = fallback_pool

    return standalone_pools


def normalize_archetype(archetype: str) -> str:
    """Resolve legacy/coarse archetype names to a concrete dataset category."""
    if archetype in CATEGORY_ALIASES:
        return random.choice(CATEGORY_ALIASES[archetype])
    return archetype


def pick_archetype(weights: Mapping[str, float] | None = None) -> str:
    """Randomly select a submission category according to weights."""
    effective = weights or DEFAULT_WORKLOAD_WEIGHTS
    keys = list(effective.keys())
    probs = list(effective.values())
    chosen = random.choices(keys, weights=probs, k=1)[0]
    return normalize_archetype(chosen)


def get_workload_sample(
    archetype: str,
    run_id: str,
    seq: int,
    available_titles: frozenset[str] | set[str] | None = None,
) -> tuple[str, str | None, str]:
    """Select a realistic C submission in O(1) from pre-cached per-category pools.

    Returns (source_code, assignment_title, category).
    """
    titles_key = (
        available_titles
        if available_titles is None or isinstance(available_titles, frozenset)
        else frozenset(available_titles)
    )
    pools = _get_cached_pools(titles_key)
    category = normalize_archetype(archetype)
    pool = pools.get(category) or pools.get("correct") or next(iter(pools.values()))

    record = random.choice(pool)
    record_id = record.get("recordId", seq)
    assignment_title = record.get("assignmentTitle")
    actual_category = str(record.get("category", category))
    source_code = str(record["sourceCode"])

    header = (
        f"/* bench_run={run_id} seq={seq} archetype={actual_category} "
        f"recordId={record_id} */\n"
    )
    return header + source_code, assignment_title, actual_category


def get_workload_source(archetype: str, run_id: str, seq: int) -> str:
    """Retrieve C source code for the requested archetype with tracing header."""
    source, _, _ = get_workload_sample(archetype, run_id, seq)
    return source
