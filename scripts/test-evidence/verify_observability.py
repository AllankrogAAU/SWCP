"""Trace continuity and metric presence check (one success + one controlled failure).

Runs against a deployed SWCP stack with the k8s/monitoring stack (Loki, Tempo, Prometheus).
It is NOT a load test: it creates at most two submissions, sequentially, through the public API
(or inspects two existing submissions with --existing-success/--existing-failure).

Checks (each PASS/FAIL, evidence saved to --out):

  1. terminal-status        both submissions reach a terminal status through the API
  2. log-trace-continuity   every pipeline log event that carries a trace_id carries the SAME one,
                            and the API, sandbox and LLM stages are all present
  3. tempo-spans            the trace exists in Tempo with spans from the instrumented services
  4. failure-identified     the controlled failure has a log event naming submission + stage + outcome
  5. resource-metric        a pod CPU/memory metric is queryable for the swcp namespace
  6. queue-metric           a queue depth/wait metric is queryable in Prometheus

Known gaps when this script was written (reported, not hidden):
  * llm-worker and deberta-router export no OpenTelemetry spans; they are covered by log
    correlation only. deberta-router logs also omit trace_id.
  * No NATS/JetStream exporter is scraped by Prometheus, so check 6 is expected to FAIL unless
    one has been added or --queue-metric points at another metric.

Standard library only. Typical use on a cluster node (monitoring URLs are auto-resolved via
kubectl), or from a laptop after `kubectl port-forward` of loki:3100, tempo:3200, prometheus:9090:

    export SWCP_USERNAME=test-student SWCP_PASSWORD=...
    python scripts/test-evidence/verify_observability.py --api-url https://<host>
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

TERMINAL = {"COMPLETED", "FAILED"}

DEFAULT_SUCCESS_SOURCE = """#include <stdio.h>

int main(void) {
    int a = 0, b = 0;
    if (scanf("%d %d", &a, &b) == 2) {
        printf("%d\\n", a + b);
    } else {
        printf("Hello, World!\\n");
    }
    return 0;
}
"""

# Controlled failure: compiles, then never terminates -> the sandbox run timeout fires.
DEFAULT_FAILURE_SOURCE = """#include <stdio.h>

int main(void) {
    volatile unsigned long spin = 0;
    for (;;) {
        spin++;
    }
    return 0;
}
"""

FAILURE_MARKERS = ("timeout", "failed", "error", "crash", "fail")

# Services that export spans today (OTEL_SERVICE_NAME in k8s/01-configmaps-secrets.yaml).
REQUIRED_SPAN_SERVICES = ("core-api", "c-sandbox-worker")


@dataclass
class Check:
    name: str
    passed: bool
    detail: str
    notes: list[str] = field(default_factory=list)


@dataclass
class LogEvent:
    timestamp_ns: int
    app: str
    event_name: str
    stage: str | None
    submission_id: str | None
    trace_id: str | None
    status: str | None
    outcome: str | None
    error_type: str | None
    raw: str


# --------------------------------------------------------------------------- HTTP helpers


def http_json(method: str, url: str, body: Any = None, token: str | None = None, timeout: float = 20.0) -> tuple[int, Any]:
    data = json.dumps(body).encode("utf-8") if body is not None else None
    request = urllib.request.Request(url, data=data, method=method)
    request.add_header("Accept", "application/json")
    if data is not None:
        request.add_header("Content-Type", "application/json")
    if token:
        request.add_header("Authorization", f"Bearer {token}")
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            raw = response.read().decode("utf-8")
            return response.status, json.loads(raw) if raw else None
    except urllib.error.HTTPError as error:
        raw = error.read().decode("utf-8", errors="replace")
        try:
            return error.code, json.loads(raw) if raw else None
        except json.JSONDecodeError:
            return error.code, raw


def resolve_monitoring_url(explicit: str | None, service: str, port: int) -> str:
    if explicit:
        return explicit.rstrip("/")
    try:
        cluster_ip = subprocess.run(
            ["kubectl", "get", "svc", service, "-n", "monitoring", "-o", "jsonpath={.spec.clusterIP}"],
            capture_output=True, text=True, timeout=10, check=False,
        ).stdout.strip()
        if cluster_ip and cluster_ip != "None":
            return f"http://{cluster_ip}:{port}"
    except (OSError, subprocess.SubprocessError):
        pass
    return f"http://localhost:{port}"


# --------------------------------------------------------------------------- API steps


def login(api: str, args: argparse.Namespace) -> str:
    if args.token:
        return args.token
    if not args.username or not args.password:
        sys.exit("Provide --token, or --username/--password (or SWCP_TOKEN / SWCP_USERNAME / SWCP_PASSWORD).")
    status, body = http_json("POST", f"{api}/api/auth/login", {"username": args.username, "password": args.password})
    if status != 200 or not isinstance(body, dict) or "accessToken" not in body:
        sys.exit(f"Login failed: HTTP {status}")
    return body["accessToken"]


def pick_assignment(api: str, token: str, explicit: str | None) -> str:
    if explicit:
        return explicit
    status, body = http_json("GET", f"{api}/api/assignments/", token=token)
    if status != 200 or not body:
        sys.exit(f"Could not list assignments (HTTP {status}); pass --assignment-id.")
    first = body[0]
    print(f"Using assignment {first['id']} ({first.get('title')})")
    return first["id"]


def create_submission(api: str, token: str, assignment_id: str, source: str, action: str, backend: str) -> str:
    payload = {"assignmentId": assignment_id, "sourceCode": source, "llmBackend": backend, "standardInput": ""}
    if action == "submit":
        url = f"{api}/api/submissions/"
        payload["action"] = "submit"
    else:
        url = f"{api}/api/submissions/{action}"
    status, body = http_json("POST", url, payload, token=token)
    if status == 409:
        sys.exit("API returned 409 Conflict: this user already has an active submission. Wait for it to finish.")
    if status not in (200, 201, 202) or not isinstance(body, dict):
        sys.exit(f"Creating submission failed: HTTP {status} {body}")
    return str(body["submissionId"]).lower()


def wait_terminal(api: str, token: str, submission_id: str, timeout_s: float) -> dict[str, Any]:
    deadline = time.monotonic() + timeout_s
    last: dict[str, Any] = {}
    while time.monotonic() < deadline:
        status, body = http_json("GET", f"{api}/api/submissions/{submission_id}", token=token)
        if status == 200 and isinstance(body, dict):
            last = body
            if str(body.get("status")) in TERMINAL:
                return body
        time.sleep(3)
    return last


# --------------------------------------------------------------------------- Loki / Tempo / Prometheus


def extract_fields(line: str) -> dict[str, Any] | None:
    start = line.find("{")
    if start < 0:
        return None
    try:
        data = json.loads(line[start:])
    except json.JSONDecodeError:
        return None
    if not isinstance(data, dict):
        return None
    for candidate in (data.get("State"), data.get("Properties"), data):
        if isinstance(candidate, dict) and candidate.get("event_name"):
            return candidate
    return None


def loki_events(loki: str, namespace: str, submission_id: str, start_ns: int, raw_out: list[dict[str, Any]]) -> list[LogEvent]:
    params = urllib.parse.urlencode({
        "query": f'{{namespace="{namespace}"}} |= "{submission_id}"',
        "start": str(start_ns),
        "end": str(time.time_ns()),
        "limit": "2000",
        "direction": "forward",
    })
    status, body = http_json("GET", f"{loki}/loki/api/v1/query_range?{params}", timeout=30)
    if status != 200 or not isinstance(body, dict):
        raise RuntimeError(f"Loki query failed: HTTP {status}")
    events: list[LogEvent] = []
    for stream in body.get("data", {}).get("result", []):
        labels = stream.get("stream", {})
        app = labels.get("app") or labels.get("container") or labels.get("pod") or "unknown"
        for ts, line in stream.get("values", []):
            raw_out.append({"ts": ts, "labels": labels, "line": line})
            fields = extract_fields(line)
            if not fields or not str(fields.get("event_name", "")).startswith("pipeline."):
                continue
            sub = fields.get("submission_id")
            if sub is not None and str(sub).lower() != submission_id:
                continue
            trace = fields.get("trace_id")
            events.append(LogEvent(
                timestamp_ns=int(ts),
                app=app,
                event_name=str(fields.get("event_name")),
                stage=fields.get("stage"),
                submission_id=str(sub).lower() if sub is not None else None,
                trace_id=str(trace).lower() if trace else None,
                status=fields.get("status"),
                outcome=fields.get("outcome"),
                error_type=fields.get("error_type"),
                raw=line,
            ))
    events.sort(key=lambda e: e.timestamp_ns)
    return events


def tempo_trace(tempo: str, trace_id: str, attempts: int = 6) -> dict[str, Any] | None:
    for _ in range(attempts):
        status, body = http_json("GET", f"{tempo}/api/traces/{trace_id}", timeout=30)
        if status == 200 and isinstance(body, dict) and (body.get("batches") or body.get("resourceSpans")):
            return body
        time.sleep(5)
    return None


def tempo_services(trace: dict[str, Any]) -> dict[str, list[str]]:
    services: dict[str, list[str]] = {}
    for batch in trace.get("batches") or trace.get("resourceSpans") or []:
        name = "unknown"
        for attr in batch.get("resource", {}).get("attributes", []):
            if attr.get("key") == "service.name":
                name = attr.get("value", {}).get("stringValue", "unknown")
        scopes = batch.get("scopeSpans") or batch.get("instrumentationLibrarySpans") or []
        for scope in scopes:
            for span in scope.get("spans", []):
                services.setdefault(name, []).append(span.get("name", "?"))
    return services


def prom_query(prom: str, query: str) -> list[dict[str, Any]]:
    params = urllib.parse.urlencode({"query": query})
    status, body = http_json("GET", f"{prom}/api/v1/query?{params}", timeout=30)
    if status != 200 or not isinstance(body, dict) or body.get("status") != "success":
        raise RuntimeError(f"Prometheus query failed ({status}): {query}")
    return body["data"]["result"]


def prom_metric_names(prom: str) -> list[str]:
    status, body = http_json("GET", f"{prom}/api/v1/label/__name__/values", timeout=30)
    if status != 200 or not isinstance(body, dict):
        return []
    return list(body.get("data", []))


# --------------------------------------------------------------------------- checks


def check_terminal(label: str, submission: dict[str, Any], expected: set[str]) -> Check:
    status = str(submission.get("status"))
    sandbox = submission.get("sandboxOutput") or {}
    classification = sandbox.get("errorClassification") if isinstance(sandbox, dict) else None
    detail = f"{label}: status={status}, errorClassification={classification}, error={submission.get('errorMessage')}"
    return Check(f"terminal-status ({label})", status in expected, detail)


def check_trace_continuity(label: str, events: list[LogEvent], action: str) -> tuple[Check, str | None]:
    if not events:
        return Check(f"log-trace-continuity ({label})", False, "no pipeline.* log events found in Loki"), None

    trace_ids = {e.trace_id for e in events if e.trace_id}
    stages_without_trace = sorted({f"{e.app}:{e.stage or e.event_name}" for e in events if not e.trace_id})

    # Each stage must be logged, with a trace_id, by the pod that actually did the work
    # (core-api also logs progress events on behalf of workers, so match on the pod label).
    required = {("core-api", "submission_enqueue"), ("c-sandbox", "sandbox")}
    if action != "run":
        required.add(("llm-worker", "llm"))
    seen_with_trace = {(e.app, e.stage) for e in events if e.trace_id and e.stage}
    missing = sorted(f"{app}:{stage}" for app, stage in required if (app, stage) not in seen_with_trace)

    trace_id = next(iter(trace_ids)) if len(trace_ids) == 1 else None
    passed = len(trace_ids) == 1 and not missing
    detail = (
        f"{len(events)} events; distinct trace_ids={sorted(trace_ids)}; "
        f"app:stage with trace_id={sorted(f'{a}:{s}' for a, s in seen_with_trace)}; "
        f"missing={missing or 'none'}"
    )
    notes = []
    if stages_without_trace:
        notes.append(f"events without trace_id: {', '.join(stages_without_trace)}")
    if action != "run" and not any(e.app == "deberta-router" for e in events):
        notes.append("no deberta-router event (backend may be forced, or routing not used)")
    return Check(f"log-trace-continuity ({label})", passed, detail, notes), trace_id


def check_tempo(label: str, tempo: str, trace_id: str | None, evidence: Path) -> Check:
    name = f"tempo-spans ({label})"
    if not trace_id:
        return Check(name, False, "no single trace_id from logs to look up")
    trace = tempo_trace(tempo, trace_id)
    if trace is None:
        return Check(name, False, f"trace {trace_id} not found in Tempo at {tempo}")
    (evidence / f"tempo-{label}-{trace_id}.json").write_text(json.dumps(trace, indent=2), encoding="utf-8")
    services = tempo_services(trace)
    missing = [s for s in REQUIRED_SPAN_SERVICES if s not in services]
    detail = "; ".join(f"{svc}: {len(spans)} spans" for svc, spans in sorted(services.items()))
    notes = []
    for uninstrumented in ("llm-worker", "deberta-router"):
        if uninstrumented not in services:
            notes.append(f"{uninstrumented}: no spans (not instrumented; covered by log correlation)")
    return Check(name, not missing, f"trace {trace_id} -> {detail}" + (f"; missing {missing}" if missing else ""), notes)


def check_failure_identified(events: list[LogEvent], submission_id: str) -> Check:
    def looks_failed(e: LogEvent) -> bool:
        values = " ".join(str(v).lower() for v in (e.status, e.outcome, e.error_type, e.event_name) if v)
        return any(marker in values for marker in FAILURE_MARKERS)

    hits = [e for e in events if e.submission_id == submission_id and e.stage and looks_failed(e)]
    if not hits:
        return Check("failure-identified", False, "no log event with submission_id + stage + failure outcome")
    first = hits[0]
    detail = (f"{first.app}: event={first.event_name} stage={first.stage} status={first.status} "
              f"outcome={first.outcome} error_type={first.error_type} trace_id={first.trace_id}")
    return Check("failure-identified", True, detail, [f"{len(hits)} matching events"])


def check_resource_metric(prom: str, query: str) -> Check:
    try:
        series = prom_query(prom, query)
    except RuntimeError as error:
        return Check("resource-metric", False, str(error))
    labelled = [s["metric"] for s in series if "pod" in s["metric"] and "namespace" in s["metric"]]
    pods = sorted({m["pod"] for m in labelled})
    detail = f"{query} -> {len(series)} series, {len(labelled)} with pod+namespace labels"
    return Check("resource-metric", bool(labelled), detail, [f"pods: {', '.join(pods[:15])}{' ...' if len(pods) > 15 else ''}"])


def check_queue_metric(prom: str, explicit: str | None) -> Check:
    if explicit:
        try:
            series = prom_query(prom, explicit)
        except RuntimeError as error:
            return Check("queue-metric", False, str(error))
        return Check("queue-metric", bool(series), f"{explicit} -> {len(series)} series")

    names = prom_metric_names(prom)
    # Only metrics that describe the SWCP message queues (NATS JetStream, or KEDA's view of them).
    # Generic "queue" metrics such as apiserver_*_inqueue_* belong to Kubernetes itself.
    candidates = [n for n in names if re.match(r"(gnatsd_|nats_|jetstream_|keda_scaler_)", n, re.IGNORECASE)]
    for name in candidates:
        try:
            if prom_query(prom, name):
                return Check("queue-metric", True, f"found queue-related metric with data: {name}",
                             [f"other candidates: {', '.join(c for c in candidates if c != name)[:300]}"])
        except RuntimeError:
            continue
    return Check(
        "queue-metric", False,
        "no NATS/JetStream/KEDA queue metric is scraped by Prometheus",
        ["known gap: NATS monitoring (:8222) is read by KEDA only; no exporter or scrape annotation exists",
         f"queue-like metric names seen: {', '.join(candidates) or 'none'}"],
    )


# --------------------------------------------------------------------------- main


def run_one(label: str, api: str, token: str, args: argparse.Namespace, assignment_id: str | None,
            source: str, existing: str | None) -> tuple[str, dict[str, Any], int]:
    start_ns = time.time_ns() - 120 * 1_000_000_000
    if existing:
        submission_id = existing.lower()
        start_ns = time.time_ns() - args.lookback_minutes * 60 * 1_000_000_000
        print(f"[{label}] inspecting existing submission {submission_id}")
    else:
        submission_id = create_submission(api, token, assignment_id or "", source, args.action, args.backend)
        print(f"[{label}] created {args.action} submission {submission_id}; waiting for terminal status...")
    submission = wait_terminal(api, token, submission_id, args.wait_timeout)
    print(f"[{label}] status={submission.get('status')}")
    return submission_id, submission, start_ns


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--api-url", default=os.getenv("SWCP_API_URL"), required=os.getenv("SWCP_API_URL") is None,
                        help="Public base URL of the API gateway, e.g. https://swcp.example (env SWCP_API_URL).")
    parser.add_argument("--username", default=os.getenv("SWCP_USERNAME"))
    parser.add_argument("--password", default=os.getenv("SWCP_PASSWORD"))
    parser.add_argument("--token", default=os.getenv("SWCP_TOKEN"), help="Bearer token instead of username/password.")
    parser.add_argument("--assignment-id", help="Assignment to submit against (default: first listed).")
    parser.add_argument("--action", choices=["hint", "submit", "run"], default="hint",
                        help="hint (default) traverses sandbox -> routing -> LLM with the shortest feedback.")
    parser.add_argument("--backend", choices=["routing", "azure", "local"], default="routing")
    parser.add_argument("--success-source", type=Path, help="C file for the success path.")
    parser.add_argument("--failure-source", type=Path, help="C file for the controlled failure (default: infinite loop).")
    parser.add_argument("--existing-success", help="Inspect this submission ID instead of creating one.")
    parser.add_argument("--existing-failure", help="Inspect this submission ID instead of creating one.")
    parser.add_argument("--lookback-minutes", type=int, default=60, help="Loki window for --existing-* IDs.")
    parser.add_argument("--wait-timeout", type=float, default=300.0, help="Seconds to wait for a terminal status.")
    parser.add_argument("--ingest-wait", type=float, default=20.0, help="Seconds to wait for log/trace ingestion.")
    parser.add_argument("--namespace", default="swcp")
    parser.add_argument("--loki-url")
    parser.add_argument("--tempo-url")
    parser.add_argument("--prom-url")
    parser.add_argument("--resource-metric",
                        default='container_memory_working_set_bytes{namespace="swcp",container!="",container!="POD"}')
    parser.add_argument("--queue-metric", help="Explicit PromQL for the queue metric (default: auto-discover).")
    parser.add_argument("--out", type=Path, help="Evidence directory (default: TestResults/test-evidence/observability-<ts>).")
    args = parser.parse_args()

    api = args.api_url.rstrip("/")
    loki = resolve_monitoring_url(args.loki_url, "loki", 3100)
    tempo = resolve_monitoring_url(args.tempo_url, "tempo", 3200)
    prom = resolve_monitoring_url(args.prom_url, "prometheus", 9090)
    stamp = datetime.now(UTC).strftime("%Y%m%d-%H%M%S")
    evidence = args.out or Path(__file__).resolve().parents[2] / "TestResults" / "test-evidence" / f"observability-{stamp}"
    evidence.mkdir(parents=True, exist_ok=True)
    print(f"API={api}  Loki={loki}  Tempo={tempo}  Prometheus={prom}")
    print(f"Evidence -> {evidence}")

    token = login(api, args)
    need_assignment = not (args.existing_success and args.existing_failure)
    assignment_id = pick_assignment(api, token, args.assignment_id) if need_assignment else None
    success_source = args.success_source.read_text(encoding="utf-8") if args.success_source else DEFAULT_SUCCESS_SOURCE
    failure_source = args.failure_source.read_text(encoding="utf-8") if args.failure_source else DEFAULT_FAILURE_SOURCE

    # Sequential on purpose: the API allows one active submission per user (409 otherwise).
    ok_id, ok_sub, ok_start = run_one("success", api, token, args, assignment_id, success_source, args.existing_success)
    bad_id, bad_sub, bad_start = run_one("failure", api, token, args, assignment_id, failure_source, args.existing_failure)

    print(f"Waiting {args.ingest_wait:.0f}s for log/trace ingestion...")
    time.sleep(args.ingest_wait)

    checks: list[Check] = []
    checks.append(check_terminal("success", ok_sub, {"COMPLETED"}))
    checks.append(check_terminal("failure", bad_sub, TERMINAL))

    raw_ok: list[dict[str, Any]] = []
    raw_bad: list[dict[str, Any]] = []
    ok_events = loki_events(loki, args.namespace, ok_id, ok_start, raw_ok)
    bad_events = loki_events(loki, args.namespace, bad_id, bad_start, raw_bad)
    (evidence / f"loki-success-{ok_id}.json").write_text(json.dumps(raw_ok, indent=2), encoding="utf-8")
    (evidence / f"loki-failure-{bad_id}.json").write_text(json.dumps(raw_bad, indent=2), encoding="utf-8")

    ok_check, ok_trace = check_trace_continuity("success", ok_events, args.action)
    bad_check, bad_trace = check_trace_continuity("failure", bad_events, args.action)
    checks += [ok_check, bad_check]
    checks.append(check_tempo("success", tempo, ok_trace, evidence))
    checks.append(check_tempo("failure", tempo, bad_trace, evidence))
    checks.append(check_failure_identified(bad_events, bad_id))
    checks.append(check_resource_metric(prom, args.resource_metric))
    checks.append(check_queue_metric(prom, args.queue_metric))

    lines = [
        "# Observability check",
        "",
        f"- Date (UTC): {datetime.now(UTC).isoformat(timespec='seconds')}",
        f"- API: {api}; Loki: {loki}; Tempo: {tempo}; Prometheus: {prom}",
        f"- Action/backend: {args.action}/{args.backend}; assignment: {assignment_id or 'n/a (existing IDs)'}",
        f"- Success submission: {ok_id} (trace {ok_trace})",
        f"- Failure submission: {bad_id} (trace {bad_trace})",
        "",
        "| Check | Result | Detail |",
        "|---|---|---|",
    ]
    for c in checks:
        detail = c.detail.replace("|", "\\|")
        if c.notes:
            detail += "<br>" + "<br>".join(n.replace("|", "\\|") for n in c.notes)
        lines.append(f"| {c.name} | {'PASS' if c.passed else 'FAIL'} | {detail} |")
    lines += ["", "## Pipeline events", ""]
    for label, events in (("success", ok_events), ("failure", bad_events)):
        lines.append(f"### {label}")
        lines.append("")
        lines.append("| app | event | stage | status | outcome | error_type | trace_id |")
        lines.append("|---|---|---|---|---|---|---|")
        for e in events:
            lines.append(f"| {e.app} | {e.event_name} | {e.stage} | {e.status} | {e.outcome} | {e.error_type} | {e.trace_id} |")
        lines.append("")

    summary = "\n".join(lines)
    (evidence / "summary.md").write_text(summary + "\n", encoding="utf-8")
    (evidence / "results.json").write_text(
        json.dumps([c.__dict__ for c in checks], indent=2), encoding="utf-8")

    print()
    for c in checks:
        print(f"{'PASS' if c.passed else 'FAIL'}  {c.name}: {c.detail}")
        for note in c.notes:
            print(f"      - {note}")
    print(f"\nSummary: {evidence / 'summary.md'}")
    return 0 if all(c.passed for c in checks) else 1


if __name__ == "__main__":
    sys.exit(main())
