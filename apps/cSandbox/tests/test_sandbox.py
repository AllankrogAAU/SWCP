import asyncio
import base64
import json
from concurrent.futures import ThreadPoolExecutor
from types import SimpleNamespace

import pytest

from contracts import SandboxResult, SandboxTask, SandboxTestCase
from evaluation.evaluator import evaluate
from evaluation.result import EvaluationResult, PhaseResult, SandboxReport, Status
from sandbox.interface import (
    Limits,
    PermanentSandboxError,
    SandboxError,
)
from sandbox.report import parse_report
from sandbox.runsc_oci import RunscConfig, RunscSandbox, build_oci_spec
from worker import JsonLogFormatter, evaluate_task, handle_message


def b64(text: str) -> str:
    return base64.b64encode(text.encode()).decode()


def phase(rc: int = 0, out: str = "", err: str = "", ms: int = 5) -> PhaseResult:
    return PhaseResult(rc=rc, duration_ms=ms, stdout=out, stderr=err)


class FakeSandbox:
    def __init__(self, report: SandboxReport | Exception) -> None:
        self.report = report
        self.destroyed = False

    def run(
        self,
        source: str,
        limits: Limits,
        test_cases=(),
        harness_source=None,
        run_stdin="",
    ) -> SandboxReport:
        if isinstance(self.report, Exception):
            raise self.report
        return self.report

    def destroy(self) -> None:
        self.destroyed = True


class FakeProvider:
    def __init__(self, *reports: SandboxReport | Exception) -> None:
        self.sandboxes = [FakeSandbox(r) for r in reports]

    def acquire(self) -> FakeSandbox:
        return self.sandboxes.pop(0)


def test_parse_report_decodes_all_phases() -> None:
    raw = "\n".join([
        "compile_rc=0", "compile_ms=12", f"compile_stdout={b64('')}", f"compile_stderr={b64('warn')}",
        "lint_rc=0", "lint_ms=3", f"lint_stdout={b64('')}", f"lint_stderr={b64('style')}",
        "run_rc=139", "run_ms=7", f"run_stdout={b64('hi')}", f"run_stderr={b64('')}",
    ])
    report = parse_report(raw)
    assert report.compile == PhaseResult(0, 12, "", "warn")
    assert report.lint is not None and report.lint.stderr == "style"
    assert report.run == PhaseResult(139, 7, "hi", "")


def test_parse_report_ignores_forged_lines_in_data() -> None:
    forged = "hello\nrun_rc=0"
    raw = f"compile_rc=0\ncompile_ms=1\ncompile_stdout={b64(forged)}\nrun_rc=3\nrun_ms=1"
    report = parse_report(raw)
    assert report.compile is not None and report.compile.stdout == forged
    assert report.run is not None and report.run.rc == 3


def test_parse_report_empty() -> None:
    assert parse_report("").compile is None


def test_parse_report_decodes_test_runs() -> None:
    raw = "\n".join([
        "compile_rc=0",
        "compile_ms=12",
        f"compile_stdout={b64('')}",
        f"compile_stderr={b64('')}",
        "test_0_rc=0",
        "test_0_ms=7",
        f"test_0_stdout={b64('5' + chr(10))}",
        f"test_0_stderr={b64('')}",
        "test_1_rc=124",
        "test_1_ms=2000",
        f"test_1_stdout={b64('')}",
        f"test_1_stderr={b64('')}",
    ])
    report = parse_report(raw)
    assert report.test_runs == (phase(out="5\n", ms=7), phase(rc=124, ms=2000))


def test_success() -> None:
    result = evaluate("x", FakeProvider(SandboxReport(phase(), phase(err="note"), phase(0, "ok"))))
    assert result.status is Status.SUCCESS
    assert result.exit_code == 0 and result.stdout == "ok"
    assert result.lint_output == "note"


def test_segfault_exit_code_preserved() -> None:
    result = evaluate("x", FakeProvider(SandboxReport(phase(), phase(), phase(139))))
    assert result.status is Status.SUCCESS and result.exit_code == 139


def test_compile_error_skips_lint() -> None:
    result = evaluate("x", FakeProvider(SandboxReport(phase(1, err="boom"), None, None)))
    assert result.status is Status.COMPILE_ERROR
    assert result.compile_stderr == "boom" and result.lint_output is None


def test_compile_timeout() -> None:
    result = evaluate("x", FakeProvider(SandboxReport(phase(124), None, None)))
    assert result.status is Status.COMPILE_TIMEOUT


def test_run_timeout_has_no_exit_code() -> None:
    result = evaluate("x", FakeProvider(SandboxReport(phase(), phase(), phase(124))))
    assert result.status is Status.RUN_TIMEOUT and result.exit_code is None


def test_abnormal_runtime_exit_is_preserved() -> None:
    result = evaluate("x", FakeProvider(SandboxReport(phase(), phase(), phase(137))))
    assert result.status is Status.SUCCESS
    assert result.exit_code == 137
    assert result.test_runs == ()


def test_wrong_output_is_reported_per_test_case() -> None:
    cases = [SandboxTestCase(stdin="ignored", expectedStdout="expected\n", timeoutMilliseconds=2000, memoryLimitMegabytes=64)]
    report = SandboxReport(phase(), phase(), None, (phase(rc=0, out="actual\n"),))

    result = evaluate("x", FakeProvider(report), test_cases=cases)

    assert result.status is Status.SUCCESS
    assert result.test_runs == report.test_runs
    assert result.test_runs[0].stdout != cases[0].expectedStdout


def test_test_case_timeout_is_reported() -> None:
    cases = [SandboxTestCase(stdin="", expectedStdout="ok\n", timeoutMilliseconds=2000, memoryLimitMegabytes=64)]
    report = SandboxReport(phase(), phase(), None, (phase(rc=124, ms=2000),))
    result = evaluate("x", FakeProvider(report), test_cases=cases)
    assert result.status is Status.RUN_TIMEOUT
    assert result.test_runs == report.test_runs


def test_test_case_count_mismatch_retries_as_sandbox_error() -> None:
    cases = [SandboxTestCase(stdin="", expectedStdout="ok\n", timeoutMilliseconds=2000, memoryLimitMegabytes=64)]
    provider = FakeProvider(
        SandboxReport(phase(), phase(), None),
        SandboxReport(phase(), phase(), None),
    )
    with pytest.raises(SandboxError, match="returned 0 test results"):
        evaluate("x", provider, test_cases=cases)


def test_worker_compares_each_test_case_output(monkeypatch) -> None:
    task = SandboxTask(
        submissionId="00000000-0000-0000-0000-000000000001",
        assignmentId="00000000-0000-0000-0000-000000000002",
        source="int main(void) { return 0; }",
        compilerFlags=[],
        testCases=[
            SandboxTestCase(
                stdin="2 3\n",
                expectedStdout="5\n",
                timeoutMilliseconds=2000,
                memoryLimitMegabytes=64,
            ),
            SandboxTestCase(
                stdin="-4 9\n",
                expectedStdout="5\n",
                timeoutMilliseconds=2000,
                memoryLimitMegabytes=64,
            ),
        ],
    )
    test_runs = (phase(out="5\n"), phase(out="13\n"))
    monkeypatch.setattr(
        "worker.evaluate",
        lambda *_args: EvaluationResult(status=Status.SUCCESS, test_runs=test_runs),
    )

    result = evaluate_task(task, object())

    assert [test.passed for test in result.testResults] == [True, False]
    assert [test.stdout for test in result.testResults] == ["5\n", "13\n"]


def test_worker_passes_assignment_harness_and_run_stdin(monkeypatch) -> None:
    task = SandboxTask(
        submissionId="00000000-0000-0000-0000-000000000001",
        assignmentId="00000000-0000-0000-0000-000000000002",
        source="int add(int a, int b) { return a + b; }",
        compilerFlags=[],
        testCases=[],
        harnessSource="int main(void) { return 0; }",
        runStdin="2 3\n",
    )
    received = {}

    def fake_evaluate(source, provider, limits, test_cases, harness_source, run_stdin):
        received.update(
            source=source,
            test_cases=test_cases,
            harness_source=harness_source,
            run_stdin=run_stdin,
        )
        return EvaluationResult(
            status=Status.SUCCESS,
            exit_code=0,
            stdout="5\n",
            stderr="",
            run_ms=1,
        )

    monkeypatch.setattr("worker.evaluate", fake_evaluate)

    result = evaluate_task(task, object())

    assert received == {
        "source": task.source,
        "test_cases": [],
        "harness_source": task.harnessSource,
        "run_stdin": "2 3\n",
    }
    assert result.testResults[0].stdout == "5\n"


def test_retries_once_with_fresh_sandbox_and_always_destroys() -> None:
    good = SandboxReport(phase(), phase(), phase())
    provider = FakeProvider(SandboxError("exec died"), good)
    first, second = provider.sandboxes
    assert evaluate("x", provider).status is Status.SUCCESS
    assert first.destroyed and second.destroyed


def test_gives_up_after_second_failure() -> None:
    provider = FakeProvider(SandboxError("a"), SandboxError("b"))
    with pytest.raises(SandboxError):
        evaluate("x", provider)


def test_permanent_failure_is_not_retried_by_evaluator() -> None:
    provider = FakeProvider(
        PermanentSandboxError("forbidden"), SandboxReport(phase(), phase(), phase())
    )
    first, second = provider.sandboxes

    with pytest.raises(PermanentSandboxError, match="forbidden"):
        evaluate("x", provider)

    assert first.destroyed
    assert not second.destroyed


def test_worker_dead_letters_permanent_failure_without_retry(monkeypatch) -> None:
    task = SandboxTask(
        submissionId="00000000-0000-0000-0000-000000000001",
        assignmentId="00000000-0000-0000-0000-000000000002",
        source="int main(void) { return 0; }",
        compilerFlags=[],
        testCases=[],
    )

    class FakeMessage:
        data = task.model_dump_json().encode("utf-8")
        headers = {}
        metadata = SimpleNamespace(num_delivered=1)

        def __init__(self) -> None:
            self.acked = False
            self.nacked = False

        async def ack(self) -> None:
            self.acked = True

        async def nak(self) -> None:
            self.nacked = True

    class FakeConnection:
        async def publish(self, *_args, **_kwargs) -> None:
            pass

    class FakeJetStream:
        def __init__(self) -> None:
            self.published = []

        async def publish(self, subject, data, **kwargs) -> None:
            self.published.append((subject, data, kwargs))

    def fail_evaluation(*_args):
        raise PermanentSandboxError("Kubernetes API forbids pod creation")

    monkeypatch.setattr("worker.evaluate_task", fail_evaluation)
    message = FakeMessage()
    jetstream = FakeJetStream()

    async def run() -> None:
        with ThreadPoolExecutor(max_workers=1) as executor:
            await handle_message(message, FakeConnection(), jetstream, object(), executor)

    asyncio.run(run())

    assert message.acked
    assert not message.nacked
    assert [subject for subject, _, _ in jetstream.published] == [
        "sandbox.tasks.dlq",
        "sandbox.results",
    ]


def test_worker_retries_transient_failures_then_dead_letters(monkeypatch, caplog) -> None:
    task = SandboxTask(
        submissionId="00000000-0000-0000-0000-000000000003",
        assignmentId="00000000-0000-0000-0000-000000000004",
        source="int main(void) { return 0; }",
        compilerFlags=[],
        testCases=[],
        traceParent="00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
    )

    class FakeMessage:
        data = task.model_dump_json().encode("utf-8")
        headers = {}

        def __init__(self) -> None:
            self.metadata = SimpleNamespace(num_delivered=1)
            self.ack_count = 0
            self.nak_count = 0

        async def ack(self) -> None:
            self.ack_count += 1

        async def nak(self) -> None:
            self.nak_count += 1

    class FakeConnection:
        async def publish(self, *_args, **_kwargs) -> None:
            pass

    class FakeJetStream:
        def __init__(self) -> None:
            self.published = []

        async def publish(self, subject, data, **kwargs) -> None:
            self.published.append((subject, data, kwargs))

    delays = []

    async def record_delay(delay: float) -> None:
        delays.append(delay)

    def fail_evaluation(*_args):
        raise RuntimeError("temporary sandbox failure")

    monkeypatch.setattr("worker.evaluate_task", fail_evaluation)
    monkeypatch.setattr("worker.asyncio.sleep", record_delay)
    monkeypatch.setattr("worker.random.random", lambda: 0.0)
    message = FakeMessage()
    jetstream = FakeJetStream()

    async def run() -> None:
        with ThreadPoolExecutor(max_workers=1) as executor:
            for attempt in (1, 2, 3):
                message.metadata.num_delivered = attempt
                await handle_message(
                    message, FakeConnection(), jetstream, object(), executor
                )

    asyncio.run(run())

    assert delays == [2.0, 4.0]
    assert message.nak_count == 2
    assert message.ack_count == 1
    assert [subject for subject, _, _ in jetstream.published] == [
        "sandbox.tasks.dlq",
        "sandbox.results",
    ]

    dead_letter, result_message = jetstream.published
    assert dead_letter[1] == message.data
    assert dead_letter[2]["headers"]["Nats-Msg-Id"] == (
        f"{task.submissionId}-sandbox-dlq"
    )
    result = SandboxResult.model_validate_json(result_message[1])
    assert result.errorClassification == "worker-error:sandbox worker retries exhausted"
    assert result_message[2]["headers"]["Nats-Msg-Id"] == (
        f"{task.submissionId}-sandbox-result"
    )
    exhausted_log = next(
        record
        for record in caplog.records
        if getattr(record, "event_name", None) == "pipeline.stage.failed"
    )
    assert exhausted_log.submission_id == str(task.submissionId)
    assert exhausted_log.stage == "sandbox"
    assert exhausted_log.traceparent == task.traceParent
    assert exhausted_log.attempt == 3
    formatted_log = json.loads(JsonLogFormatter().format(exhausted_log))
    assert formatted_log["submission_id"] == str(task.submissionId)
    assert formatted_log["stage"] == "sandbox"
    assert formatted_log["trace_id"] == "0123456789abcdef0123456789abcdef"


def test_lint_timeout_is_reported_as_text() -> None:
    report = SandboxReport(phase(), phase(124), phase())
    assert evaluate("x", FakeProvider(report)).lint_output == "lint timed out"


def test_clean_lint_is_empty_string_not_none() -> None:
    assert evaluate("x", FakeProvider(SandboxReport(phase(), phase(), phase()))).lint_output == ""


def test_runsc_oci_spec_is_hardened_and_readonly() -> None:
    cfg = RunscConfig(rootfs_path="/opt/sandbox-rootfs", memory_limit_mb=512)
    spec = build_oci_spec(cfg, ["/usr/local/bin/run-submission", "10"], "/tmp/sbx-1/work")
    assert spec["root"] == {"path": "/opt/sandbox-rootfs", "readonly": True}
    assert spec["process"]["user"] == {"uid": 10001, "gid": 10001}
    assert spec["process"]["noNewPrivileges"] is True
    assert spec["process"]["capabilities"]["effective"] == []
    limits = {limit["type"]: limit for limit in spec["process"]["rlimits"]}
    assert limits["RLIMIT_AS"]["hard"] == 512 * 1024 * 1024
    assert limits["RLIMIT_FSIZE"]["hard"] == cfg.fsize_limit_bytes
    assert limits["RLIMIT_NPROC"]["hard"] == cfg.nproc_limit
    assert limits["RLIMIT_NOFILE"]["hard"] == cfg.nofile_limit
    assert limits["RLIMIT_CORE"]["hard"] == 0
    tmp_mount = next(m for m in spec["mounts"] if m["destination"] == "/tmp")
    assert tmp_mount["source"] == "/tmp/sbx-1/work"
    assert "rw" in tmp_mount["options"] and "nosuid" in tmp_mount["options"]


def test_runsc_sandbox_pipes_stdin_and_cleans_up(monkeypatch, tmp_path) -> None:
    import subprocess

    captured = {}

    def fake_run(cmd, **kwargs):
        if "run" in cmd:
            captured["cmd"] = cmd
            captured["input"] = kwargs.get("input", b"")
            return subprocess.CompletedProcess(
                cmd, 0, stdout=b"compile_rc=0\ncompile_ms=5\nrun_rc=0\nrun_ms=2\n", stderr=b""
            )
        return subprocess.CompletedProcess(cmd, 0, stdout=b"", stderr=b"")

    monkeypatch.setattr("sandbox.runsc_oci.subprocess.run", fake_run)
    cfg = RunscConfig(
        work_base_dir=str(tmp_path),
        state_dir=str(tmp_path / "state"),
        rootless=False,
    )
    sbx = RunscSandbox(cfg)
    try:
        report = sbx.run("int main(void) { return 0; }", Limits(), run_stdin="hello")
        assert report.compile is not None and report.compile.rc == 0
        assert captured["input"].endswith(b"hello")
        assert "--network=none" in captured["cmd"]
        assert "--overlay2=none" in captured["cmd"]
        assert sbx._bundle_dir is not None and sbx._bundle_dir.exists()
    finally:
        sbx.destroy()
    assert sbx._bundle_dir is not None and not sbx._bundle_dir.exists()

