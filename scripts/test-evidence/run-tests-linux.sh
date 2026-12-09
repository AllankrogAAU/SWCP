#!/usr/bin/env bash
# Run every automated test of SWCP on Linux and collect results and coverage per module.
#
#   .NET  (apps/apiGateway/api.slnx): Core API, LLM Worker, Contracts, API Gateway
#         - NATS JetStream tests run against a disposable NATS container
#         - reconciler tests start PostgreSQL through Testcontainers (needs Docker)
#   C-Sandbox Worker (apps/cSandbox): unit tests, JetStream reliability tests and, when
#         runsc is available, the gVisor integration tests
#   DeBERTa router (apps/debertaRouter): unit tests
#
# Output (default TestResults/test-evidence/linux-<timestamp>/):
#   test-report.md             pass/fail per module and class + coverage per component
#                              (all code and logic only) <- start here
#   coverage-summary.md        key-class summary from coverage_summary.py
#   dotnet/dotnet-tests.trx    .NET test results
#   dotnet/coverage.opencover.xml    .NET coverage (Core API, LLM Worker, ...)
#   csandbox-tests.xml / csandbox-coverage.xml   C-Sandbox JUnit + Cobertura
#   router-tests.xml / router-coverage.xml       router JUnit + Cobertura
#   logs/*.log                 full console output of each step
#
# Usage:
#   scripts/test-evidence/run-tests-linux.sh [options]
#
# Options:
#   --out DIR           output directory
#   --gvisor MODE       sudo (default if runsc is installed) | rootless | off
#   --skip-dotnet       skip the .NET tests
#   --skip-python       skip the C-Sandbox and router tests
#   --no-nats           do not start NATS (JetStream tests are then skipped)
#   -h, --help          show this help
#
# Environment overrides: PYTHON (default python3), VENV (default ~/.cache/swcp-test-venv),
# NATS_PORT (default 14222), SANDBOX_ROOTFS_PATH (default /opt/sandbox-rootfs; built from
# apps/cSandbox/Dockerfile.worker into /tmp/swcp-sandbox-rootfs if missing).

set -uo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SCRIPT_DIR="$REPO_ROOT/scripts/test-evidence"

OUT=""
GVISOR=""
SKIP_DOTNET=0
SKIP_PYTHON=0
START_NATS=1
PYTHON="${PYTHON:-python3}"
VENV="${VENV:-$HOME/.cache/swcp-test-venv}"
NATS_PORT="${NATS_PORT:-14222}"
NATS_CONTAINER="swcp-test-nats-$$"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --out) OUT="$2"; shift 2 ;;
        --gvisor) GVISOR="$2"; shift 2 ;;
        --skip-dotnet) SKIP_DOTNET=1; shift ;;
        --skip-python) SKIP_PYTHON=1; shift ;;
        --no-nats) START_NATS=0; shift ;;
        -h|--help) awk 'NR>1 && /^#/ {sub(/^# ?/, ""); print; next} NR>1 {exit}' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "Unknown option: $1 (see --help)" >&2; exit 2 ;;
    esac
done

OUT="${OUT:-$REPO_ROOT/TestResults/test-evidence/linux-$(date +%Y%m%d-%H%M%S)}"
mkdir -p "$OUT/logs"
OUT="$(cd "$OUT" && pwd)"

c_info() { printf '\n\033[1;36m== %s ==\033[0m\n' "$*"; }
c_warn() { printf '\033[1;33mWARNING: %s\033[0m\n' "$*" | tee -a "$OUT/logs/warnings.log"; }
c_err()  { printf '\033[1;31mERROR: %s\033[0m\n' "$*" >&2; }

FAILED_STEPS=()
NOTES=()

# ---------------------------------------------------------------- prerequisites
c_info "Checking prerequisites"
need() { command -v "$1" >/dev/null 2>&1 || { c_err "'$1' not found: $2"; exit 1; }; }
need git "install git"
need "$PYTHON" "install Python 3.11+"
[[ $SKIP_DOTNET -eq 1 ]] || need dotnet "install the .NET 10 SDK (https://dot.net)"

DOCKER_OK=0
if command -v docker >/dev/null 2>&1 && docker info >/dev/null 2>&1; then
    DOCKER_OK=1
else
    c_warn "Docker is not usable by this user: NATS, PostgreSQL (reconciler) and rootfs build are unavailable."
    c_warn "Fix with: sudo usermod -aG docker \$USER (then log in again), or start the Docker daemon."
    START_NATS=0
fi

if [[ -z "$GVISOR" ]]; then
    if command -v runsc >/dev/null 2>&1; then GVISOR=sudo; else GVISOR=off; fi
fi
case "$GVISOR" in sudo|rootless|off) ;; *) c_err "--gvisor must be sudo, rootless or off"; exit 2 ;; esac
if [[ "$GVISOR" != off ]] && ! command -v runsc >/dev/null 2>&1; then
    c_warn "runsc not found; gVisor integration tests disabled (see scripts/install-gvisor-node.sh)."
    GVISOR=off
fi
echo "repo: $REPO_ROOT"
echo "out:  $OUT"
echo "gVisor integration: $GVISOR"

# ---------------------------------------------------------------- NATS
cleanup() {
    if [[ $START_NATS -eq 1 ]]; then docker rm -f "$NATS_CONTAINER" >/dev/null 2>&1 || true; fi
}
trap cleanup EXIT

if [[ $START_NATS -eq 1 ]]; then
    c_info "Starting disposable NATS JetStream on port $NATS_PORT"
    if docker run -d --rm --name "$NATS_CONTAINER" -p "$NATS_PORT:4222" nats:2.12-alpine -js >/dev/null; then
        for _ in $(seq 1 30); do
            (exec 3<>"/dev/tcp/127.0.0.1/$NATS_PORT") 2>/dev/null && break
            sleep 1
        done
        sleep 1   # port is published before the server has finished starting
        export SWCP_NATS_TEST_URL="nats://127.0.0.1:$NATS_PORT"
        export NATS_URL="$SWCP_NATS_TEST_URL"
        export SANDBOX_RELIABILITY_INTEGRATION=1
    else
        c_warn "Could not start NATS (port $NATS_PORT in use? set NATS_PORT=...). JetStream tests will be skipped."
        START_NATS=0
    fi
fi
[[ $START_NATS -eq 1 ]] || NOTES+=("JetStream tests skipped: no NATS server")

# ---------------------------------------------------------------- .NET
OPENCOVER=""
if [[ $SKIP_DOTNET -eq 0 ]]; then
    c_info "dotnet test (Core API, LLM Worker, Contracts, API Gateway)"
    [[ $DOCKER_OK -eq 1 ]] || NOTES+=("SubmissionReconcilerTests need Docker (Testcontainers) and will fail without it")
    dotnet test "$REPO_ROOT/apps/apiGateway/api.slnx" \
        --collect:"XPlat Code Coverage" \
        --results-directory "$OUT/dotnet" \
        --logger "trx;LogFileName=dotnet-tests.trx" \
        --logger "console;verbosity=normal" \
        -- DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=opencover \
        2>&1 | tee "$OUT/logs/dotnet.log"
    rc=${PIPESTATUS[0]}
    [[ $rc -eq 0 ]] || { FAILED_STEPS+=("dotnet test (exit $rc)"); c_warn "dotnet test failed (exit $rc)"; }

    # One report per test project; keep the largest (the SWCP.Tests one) at a stable path.
    largest="$(find "$OUT/dotnet" -name coverage.opencover.xml -printf '%s %p\n' 2>/dev/null | sort -nr | head -1 | cut -d' ' -f2-)"
    if [[ -n "$largest" ]]; then
        cp "$largest" "$OUT/dotnet/coverage.opencover.xml" 2>/dev/null || true
        OPENCOVER="$OUT/dotnet/coverage.opencover.xml"
    else
        c_warn "No coverage.opencover.xml produced."
    fi
fi

# ---------------------------------------------------------------- Python
if [[ $SKIP_PYTHON -eq 0 ]]; then
    c_info "Python environment ($VENV)"
    if [[ ! -x "$VENV/bin/python" ]]; then
        "$PYTHON" -m venv "$VENV" || { c_err "python venv failed (Debian/Ubuntu: sudo apt install python3-venv)"; exit 1; }
    fi
    "$VENV/bin/python" -m pip install --quiet --upgrade pip >/dev/null
    "$VENV/bin/python" -m pip install --quiet -r "$REPO_ROOT/apps/cSandbox/requirements.txt" pytest pytest-cov \
        2>&1 | tee "$OUT/logs/pip.log"
    PY="$VENV/bin/python"

    # --- C-Sandbox: unit + JetStream reliability tests (as the current user)
    c_info "pytest C-Sandbox Worker (unit + reliability)"
    export COVERAGE_FILE="$OUT/.coverage.csandbox"
    rm -f "$COVERAGE_FILE"
    ( cd "$REPO_ROOT/apps/cSandbox" && "$PY" -m pytest tests -v -p no:cacheprovider \
        --ignore=tests/test_integration.py \
        --cov=. --cov-branch --cov-report= \
        --junitxml="$OUT/csandbox-tests.xml" ) 2>&1 | tee "$OUT/logs/csandbox.log"
    rc=${PIPESTATUS[0]}
    [[ $rc -eq 0 ]] || { FAILED_STEPS+=("C-Sandbox pytest (exit $rc)"); c_warn "C-Sandbox pytest failed (exit $rc)"; }

    # --- C-Sandbox: gVisor integration tests
    if [[ "$GVISOR" != off ]]; then
        ROOTFS="${SANDBOX_ROOTFS_PATH:-/opt/sandbox-rootfs}"
        if [[ ! -d "$ROOTFS" ]]; then
            ROOTFS=/tmp/swcp-sandbox-rootfs
            if [[ ! -d "$ROOTFS" && $DOCKER_OK -eq 1 ]]; then
                c_info "Building sandbox rootfs into $ROOTFS"
                ( cd "$REPO_ROOT/apps/cSandbox" \
                  && docker build --target sandbox-rootfs -f Dockerfile.worker -t swcp-sandbox-rootfs:test . \
                  && cid="$(docker create swcp-sandbox-rootfs:test)" \
                  && docker cp "$cid:/rootfs" "$ROOTFS"; rc=$?; docker rm "${cid:-x}" >/dev/null 2>&1; exit $rc ) \
                  2>&1 | tee "$OUT/logs/rootfs-build.log"
            fi
        fi
        if [[ -d "$ROOTFS" ]]; then
            c_info "pytest C-Sandbox gVisor integration ($GVISOR, rootfs $ROOTFS)"
            sandbox_env=(
                SANDBOX_INTEGRATION=1
                SANDBOX_ROOTFS_PATH="$ROOTFS"
                SANDBOX_RUNSC_BIN="$(command -v runsc)"
                SANDBOX_RUNSC_STATE_DIR=/tmp/swcp-runsc-state
                SANDBOX_WORK_BASE_DIR=/tmp/swcp-sandbox-work
                COVERAGE_FILE="$COVERAGE_FILE"
                PYTHONDONTWRITEBYTECODE=1
            )
            pytest_args=(-m pytest tests/test_integration.py -v -p no:cacheprovider
                         --cov=. --cov-branch --cov-append --cov-report=
                         --junitxml="$OUT/csandbox-integration-tests.xml")
            if [[ "$GVISOR" == sudo ]]; then
                echo "(sudo is needed to run runsc as root; you may be asked for your password)"
                ( cd "$REPO_ROOT/apps/cSandbox" && sudo env "${sandbox_env[@]}" SANDBOX_RUNSC_ROOTLESS=0 \
                    "$PY" "${pytest_args[@]}" ) 2>&1 | tee "$OUT/logs/csandbox-integration.log"
                rc=${PIPESTATUS[0]}
                sudo chown -R "$(id -u):$(id -g)" "$OUT" 2>/dev/null || true
            else
                ( cd "$REPO_ROOT/apps/cSandbox" && env "${sandbox_env[@]}" SANDBOX_RUNSC_ROOTLESS=1 \
                    "$PY" "${pytest_args[@]}" ) 2>&1 | tee "$OUT/logs/csandbox-integration.log"
                rc=${PIPESTATUS[0]}
            fi
            [[ $rc -eq 0 ]] || { FAILED_STEPS+=("C-Sandbox gVisor integration (exit $rc)"); c_warn "gVisor integration tests failed (exit $rc)"; }
        else
            c_warn "No sandbox rootfs (set SANDBOX_ROOTFS_PATH); gVisor integration tests not run."
            NOTES+=("gVisor integration tests not run: no rootfs")
        fi
    else
        NOTES+=("gVisor integration tests not run (--gvisor off or runsc missing)")
    fi

    # C-Sandbox Cobertura report (unit + reliability + integration if run)
    ( cd "$REPO_ROOT/apps/cSandbox" && "$PY" -m coverage xml -o "$OUT/csandbox-coverage.xml" \
        && "$PY" -m coverage report --skip-empty ) 2>&1 | tee "$OUT/logs/csandbox-coverage.log"

    # --- DeBERTa router (pure functions; no model or torch needed)
    c_info "pytest DeBERTa router"
    export COVERAGE_FILE="$OUT/.coverage.router"
    rm -f "$COVERAGE_FILE"
    ( cd "$REPO_ROOT/apps/debertaRouter" && "$PY" -m pytest tests -v -p no:cacheprovider \
        --cov=. --cov-branch --cov-report=xml:"$OUT/router-coverage.xml" \
        --junitxml="$OUT/router-tests.xml" ) 2>&1 | tee "$OUT/logs/router.log"
    rc=${PIPESTATUS[0]}
    [[ $rc -eq 0 ]] || { FAILED_STEPS+=("router pytest (exit $rc)"); c_warn "router pytest failed (exit $rc)"; }
    unset COVERAGE_FILE
    REPORT_PY="$PY"
else
    REPORT_PY="$PYTHON"
fi

# ---------------------------------------------------------------- reports
c_info "Writing reports"
STATUS="passed"
[[ ${#FAILED_STEPS[@]} -eq 0 ]] || STATUS="FAILED: ${FAILED_STEPS[*]}"
{
    echo "- Commit: $(git -C "$REPO_ROOT" rev-parse --short HEAD) on $(git -C "$REPO_ROOT" rev-parse --abbrev-ref HEAD)$( [[ -n "$(git -C "$REPO_ROOT" status --porcelain)" ]] && echo ' (with uncommitted changes)')"
    echo "- Date (UTC): $(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "- Host: $(uname -srm); $( . /etc/os-release 2>/dev/null && echo "$PRETTY_NAME")"
    echo "- Tools: dotnet $(dotnet --version 2>/dev/null || echo n/a); $("$REPORT_PY" --version 2>&1); runsc $(runsc --version 2>/dev/null | head -1 | awk '{print $NF}' || echo n/a); docker $(docker --version 2>/dev/null | awk '{print $3}' | tr -d , || echo n/a)"
    echo "- gVisor integration mode: $GVISOR"
    echo "- Overall: $STATUS"
    for n in "${NOTES[@]}"; do echo "- Note: $n"; done
} > "$OUT/header.md"

report_args=(--out "$OUT/test-report.md" --header "$OUT/header.md")
[[ -f "$OUT/dotnet/dotnet-tests.trx" ]] && report_args+=(--trx "$(find "$OUT/dotnet" -name dotnet-tests.trx | head -1)")
for trx in $(find "$OUT/dotnet" -name '*.trx' ! -name dotnet-tests.trx 2>/dev/null); do report_args+=(--trx "$trx"); done
[[ -f "$OUT/csandbox-tests.xml" ]] && report_args+=(--junit "C-Sandbox Worker=$OUT/csandbox-tests.xml")
[[ -f "$OUT/csandbox-integration-tests.xml" ]] && report_args+=(--junit "C-Sandbox Worker (gVisor)=$OUT/csandbox-integration-tests.xml")
[[ -f "$OUT/router-tests.xml" ]] && report_args+=(--junit "DeBERTa router=$OUT/router-tests.xml")
[[ -n "$OPENCOVER" ]] && report_args+=(--opencover "$OPENCOVER")
[[ -f "$OUT/csandbox-coverage.xml" ]] && report_args+=(--cobertura "C-Sandbox Worker=$OUT/csandbox-coverage.xml")
[[ -f "$OUT/router-coverage.xml" ]] && report_args+=(--cobertura "DeBERTa router=$OUT/router-coverage.xml")
"$REPORT_PY" "$SCRIPT_DIR/test_report.py" "${report_args[@]}" || FAILED_STEPS+=("test_report.py")

summary_args=(--out "$OUT/coverage-summary.md")
[[ -n "$OPENCOVER" ]] && summary_args+=(--opencover "$OPENCOVER")
[[ -f "$OUT/csandbox-coverage.xml" ]] && summary_args+=(--cobertura "$OUT/csandbox-coverage.xml")
if [[ ${#summary_args[@]} -gt 2 ]]; then
    "$REPORT_PY" "$SCRIPT_DIR/coverage_summary.py" "${summary_args[@]}" >/dev/null \
        || c_warn "coverage_summary.py failed"
fi

echo
if [[ ${#FAILED_STEPS[@]} -eq 0 ]]; then
    printf '\033[1;32mAll test steps passed.\033[0m\n'
else
    printf '\033[1;31mFailed steps: %s\033[0m\n' "${FAILED_STEPS[*]}"
fi
echo "Report:   $OUT/test-report.md"
echo "Evidence: $OUT"
[[ ${#FAILED_STEPS[@]} -eq 0 ]]
