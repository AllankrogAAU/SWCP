# C-Sandbox tests

Run these commands from `apps/cSandbox`.

## Install test dependencies

```bash
python -m venv .venv
source .venv/bin/activate
python -m pip install -r requirements.txt
```

## Unit and contract tests

These tests do not need a runsc installation or the application stack:

```bash
python -m pytest -q tests/test_sandbox.py tests/test_contracts.py
```

To collect all tests, including the opt-in integration tests (which are skipped
unless enabled):

```bash
python -m pytest -q tests
```

## Queue retry, deduplication, and recovery tests

The local Python tests cover retry backoff, exhaustion, dead-letter contents,
and stable result IDs. Core API tests cover stale-submission reconciliation and
duplicate sandbox/LLM results. The reconciliation test starts a disposable
PostgreSQL Testcontainer, so Docker must be running:

```bash
cd ../
dotnet test SWCP.Tests/SWCP.Tests.csproj --filter "FullyQualifiedName~SubmissionReconcilerTests|FullyQualifiedName~SandboxResultConsumerTests|FullyQualifiedName~LlmResultConsumerTests"
cd cSandbox
```

The opt-in JetStream tests verify publish deduplication and redelivery of
unacknowledged work after a consumer disconnect. Use a disposable NATS server
with JetStream enabled. For example, in another terminal:

```bash
docker run --rm --name swcp-reliability-nats -p 4222:4222 nats:2.11-alpine -js
```

Then run:

```bash
SANDBOX_RELIABILITY_INTEGRATION=1 \
NATS_URL=nats://localhost:4222 \
python -m pytest -v tests/test_reliability_integration.py
```

Stop the disposable server with `docker stop swcp-reliability-nats` when finished.

The automated tests exercise retry, reconciliation, deduplication, and
redelivery behavior locally. They do not verify recovery in a running SWCP
cluster. For optional cluster-level worker recovery checks, use a disposable
non-production environment:

1. Interrupt task publication after submission persistence; verify the
   reconciler republishes the work or the submission reaches `FAILED`.
2. Deliver a task or result twice; verify there is one downstream LLM task and
   no duplicate terminal notification.
3. Stop a C-Sandbox worker and an LLM worker while each has work in flight;
   verify redelivery/recovery and eventual terminal status.
4. Cause repeated transient worker failures; verify retries and final
   failure/DLQ behavior.
5. Verify recovery completes within the five-minute target.

Use NATS consumer/stream state and worker/Core API logs to verify outcomes.
Never run these failure-injection steps against production.

## Sandbox execution, isolation, and cleanup tests

The integration suite uses a real runsc runtime and the sandbox rootfs. Check
that `runsc --version` works. The default rootfs path is
`/opt/sandbox-rootfs`; set `SANDBOX_ROOTFS_PATH` if yours is elsewhere.

To build and extract the rootfs from the project's Dockerfile:

```bash
docker build --target sandbox-rootfs -f Dockerfile.worker -t swcp-sandbox-rootfs:test .
container_id=$(docker create swcp-sandbox-rootfs:test)
docker cp "$container_id:/rootfs" /tmp/swcp-sandbox-rootfs
docker rm "$container_id"
```

Then enable the integration tests. If the host supports rootless runsc, run as
your normal user:

```bash
SANDBOX_INTEGRATION=1 \
SANDBOX_RUNSC_ROOTLESS=1 \
SANDBOX_ROOTFS_PATH=/tmp/swcp-sandbox-rootfs \
SANDBOX_RUNSC_STATE_DIR=/tmp/swcp-runsc-state \
SANDBOX_WORK_BASE_DIR=/tmp/swcp-sandbox-work \
python -m pytest -v tests/test_integration.py
```

If rootless runsc is unavailable or blocked by host policy, run pytest with
privileges and set `SANDBOX_RUNSC_ROOTLESS=0`. With the virtual environment
above:

```bash
sudo -A env \
  SANDBOX_INTEGRATION=1 \
  SANDBOX_RUNSC_ROOTLESS=0 \
  SANDBOX_ROOTFS_PATH=/tmp/swcp-sandbox-rootfs \
  SANDBOX_RUNSC_STATE_DIR=/tmp/swcp-runsc-state \
  SANDBOX_WORK_BASE_DIR=/tmp/swcp-sandbox-work \
  "$VIRTUAL_ENV/bin/python" -m pytest -v tests/test_integration.py
```

The suite covers compilation and lint outcomes, process timeouts, abnormal
termination, output comparison, write boundaries, blocked networking, and
cleanup. Afterward, check the matching runtime state directory for remaining
containers:

```bash
runsc --root=/tmp/swcp-runsc-state list
```

For rootful runs, prefix that command with `sudo -A`.
