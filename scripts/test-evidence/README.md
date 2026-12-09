# Test evidence: coverage and observability

Tools that produce evidence for the white-box coverage and observability test items.
None of them change application code or configuration.

| File | What it does | Where it runs |
|---|---|---|
| `Run-Coverage.ps1` | Runs the .NET tests and the C-Sandbox unit tests with branch coverage, then calls `coverage_summary.py`. | Locally, no cluster |
| `coverage_summary.py` | Reads the coverage reports and writes a Markdown summary: coverage per component, coverage of the classes behind the tested pipeline behaviour, and the source lines whose branches are still untested. | Locally (or on CI artifacts) |
| `verify_observability.py` | Sends one successful and one deliberately failing submission through the deployed system, then checks Loki, Tempo and Prometheus for a continuous trace, identifiable failure logs, and the required metrics. | Against a deployed stack with `k8s/monitoring` |

## 1. Branch coverage

```powershell
./scripts/test-evidence/Run-Coverage.ps1                 # writes TestResults/test-evidence/coverage-<timestamp>/
./scripts/test-evidence/Run-Coverage.ps1 -SkipSandbox    # .NET only
```

The script:

1. Runs `dotnet test apps/apiGateway/api.slnx`, which covers Core API and LLM Worker and produces an OpenCover report.
2. Runs `pytest` in `apps/cSandbox` with `--cov-branch`, producing a Cobertura report. The opt-in
   sandbox integration tests stay skipped unless `SANDBOX_INTEGRATION=1` is set.
3. Writes `coverage-summary.md` with the commit, date, tool versions and test result at the top.
   The raw reports and test results are kept in the same folder.

To summarise existing reports, for example ones downloaded from CI:

```bash
python scripts/test-evidence/coverage_summary.py --opencover <coverage.opencover.xml> --cobertura <coverage.xml> --out summary.md
```

The summary reports measurements only; no coverage threshold is enforced. Use the
untested-branch list to propose tests for important behaviour, not to raise a percentage.

## 2. Trace and metric presence

```bash
export SWCP_API_URL=https://<host>            # the ingress / api-gateway URL
export SWCP_USERNAME=<test student> SWCP_PASSWORD=<password>
python3 scripts/test-evidence/verify_observability.py
```

Run it on a cluster node, where it finds Loki, Tempo and Prometheus with `kubectl`. To run it
from a laptop, port-forward them first:

```bash
kubectl -n monitoring port-forward svc/loki 3100:3100 &
kubectl -n monitoring port-forward svc/tempo 3200:3200 &
kubectl -n monitoring port-forward svc/prometheus 9090:9090 &
```

The script needs only Python 3.11+; it has no package dependencies. Step by step:

1. Logs in and picks the first assignment, unless `--assignment-id` is given.
2. Creates a `hint` submission with a small valid C program and waits until it finishes.
3. Creates a second `hint` submission with an infinite loop. This is the controlled failure:
   the sandbox's run timeout stops it.
4. Queries Loki for each submission's `pipeline.*` log events. It checks that core-api,
   c-sandbox and llm-worker each logged their stage with the **same** trace ID.
5. Fetches that trace from Tempo and checks for spans from core-api and c-sandbox-worker.
6. Checks that the failing submission has a log event naming the submission, the stage and the
   outcome (for example `run_timeout`).
7. Queries Prometheus for a pod resource metric (container memory in the `swcp` namespace) and
   searches for a queue-depth metric.

Each check prints PASS or FAIL. The exit code is 0 only when every check passes. The evidence
folder (`TestResults/test-evidence/observability-<timestamp>/`) contains `summary.md`,
`results.json`, the raw Loki lines and the Tempo traces.

### Notes for the shared campus server

- Use a separate test account so the two submissions don't mix with anyone's own history.
  The run makes two short LLM calls (`hint` is the cheapest action).
- The failing submission occupies one sandbox slot until its run timeout fires. Nothing is
  deleted or restarted, and no load is generated, so others can keep using the server.
- To inspect submissions made by hand in the UI instead, pass their IDs:
  `--existing-success <id> --existing-failure <id>`.
- If no password login is available, pass a bearer token with `--token`.

### Expected results with the current code

| Check | Expectation |
|---|---|
| log-trace-continuity | Should pass. deberta-router logs no `trace_id`; it is listed as a note. |
| tempo-spans | Should pass for core-api and c-sandbox-worker. llm-worker and deberta-router export no spans; this is noted, not failed. |
| queue-metric | **Expected to fail.** Prometheus scrapes no NATS/JetStream exporter, and NATS `:8222` is read only by KEDA. Record this as an open gap, or pass `--queue-metric '<promql>'` if such a metric exists. |
