#!/usr/bin/env bash
# ==============================================================================
# run-benchmarks.sh
# Builds and runs the containerized SWCP benchmark suite on host network.
# Supports both on-cluster execution and off-cluster remote execution via
# --ssh-host <user@control-node> (out-of-band kubectl + monitoring tunnels).
# ==============================================================================
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"

# shellcheck source=scripts/lib-benchmark-cluster.sh
source "$ROOT/scripts/lib-benchmark-cluster.sh"

mkdir -p "$ROOT/benchmarks/results"

# Parse script-level options while preserving python CLI args
IS_MOCK_SUITE=0
IS_AZURE_MOCK_SUITE=0
AZURE_MOCK_DISABLED=0
IS_RUN_CMD=0
HAS_HELP=0
SKIP_WORKER_COOLDOWN="${SKIP_WORKER_COOLDOWN:-0}"
SWCP_CONTROL_SSH="${SWCP_CONTROL_SSH:-}"
TARGET_URL="http://localhost"
TARGET_URL_SET=0
CONTAINER_ARGS=()

i=1
argc=$#
args=("$@")
idx=0
while [ "$idx" -lt "$argc" ]; do
  arg="${args[$idx]}"
  case "$arg" in
    --skip-worker-cooldown)
      SKIP_WORKER_COOLDOWN=1
      idx=$((idx + 1))
      continue
      ;;
    --mock-azure)
      IS_AZURE_MOCK_SUITE=1
      idx=$((idx + 1))
      continue
      ;;
    --no-mock-azure)
      AZURE_MOCK_DISABLED=1
      idx=$((idx + 1))
      continue
      ;;
    --ssh-host)
      if [ $((idx + 1)) -ge "$argc" ]; then
        echo "Error: --ssh-host requires an argument (e.g. user@control-node)" >&2
        exit 1
      fi
      SWCP_CONTROL_SSH="${args[$((idx + 1))]}"
      idx=$((idx + 2))
      continue
      ;;
    --ssh-host=*)
      SWCP_CONTROL_SSH="${arg#--ssh-host=}"
      idx=$((idx + 1))
      continue
      ;;
    --target-url)
      CONTAINER_ARGS+=("$arg")
      if [ $((idx + 1)) -lt "$argc" ]; then
        TARGET_URL="${args[$((idx + 1))]}"
        TARGET_URL_SET=1
        CONTAINER_ARGS+=("$TARGET_URL")
        idx=$((idx + 2))
        continue
      fi
      ;;
    --target-url=*)
      TARGET_URL="${arg#--target-url=}"
      TARGET_URL_SET=1
      ;;
    -h|--help)
      HAS_HELP=1
      ;;
    run)
      IS_RUN_CMD=1
      ;;
    obj2_infinite_gpu|infinite_gpu|--mock-llm)
      IS_MOCK_SUITE=1
      ;;
    sla_curve|obj4_sla_curve|obj1_bottleneck|--suite=sla_curve|--suite=obj4_sla_curve|--suite=obj1_bottleneck)
      IS_AZURE_MOCK_SUITE=1
      ;;
  esac
  CONTAINER_ARGS+=("$arg")
  idx=$((idx + 1))
done
unset i argc args idx

export SWCP_CONTROL_SSH

if [ -n "$SWCP_CONTROL_SSH" ] && [ "$TARGET_URL_SET" -eq 0 ]; then
  SSH_HOST_PART="${SWCP_CONTROL_SSH#*@}"
  TARGET_URL="http://${SSH_HOST_PART}"
  if [ "$HAS_HELP" -eq 0 ]; then
    CONTAINER_ARGS+=(--target-url "$TARGET_URL")
  fi
fi

DRAIN_TIMEOUT="${DRAIN_TIMEOUT:-90}"
WORKER_COOLDOWN_TIMEOUT="${WORKER_COOLDOWN_TIMEOUT:-360}"
MOCK_ACTIVE=0
AZURE_MOCK_ACTIVE=0
if [ "$AZURE_MOCK_DISABLED" -eq 1 ]; then
  IS_AZURE_MOCK_SUITE=0
fi

cleanup_mock() {
  if [ "$MOCK_ACTIVE" -eq 1 ] || [ "$AZURE_MOCK_ACTIVE" -eq 1 ]; then
    echo ""
    echo "=== Restoring Cluster LLM Mode ==="
    RESTORE_PATCH=""
    if [ "$MOCK_ACTIVE" -eq 1 ]; then
      RESTORE_PATCH+="\"LocalLlm__MockEnabled\":\"false\",\"LocalLlm__OverflowBaseUrl\":\"$RESTORE_OVERFLOW_URL\",\"LocalLlm__PrimaryMaxConcurrent\":\"$RESTORE_THRESHOLD\",\"LocalLlm__MaxConcurrent\":\"$RESTORE_SEQS\",\"LocalLlm__MaxAckPending\":\"$RESTORE_MAX_ACK\","
    fi
    if [ "$AZURE_MOCK_ACTIVE" -eq 1 ]; then
      RESTORE_PATCH+="\"AzureAIFoundry__MockEnabled\":\"false\","
    fi
    run_kubectl patch configmap llm-worker-config -n swcp --type=merge \
      -p "{\"data\":{${RESTORE_PATCH%,}}}" || true
    run_kubectl rollout restart deployment/llm-worker -n swcp || true
    run_kubectl rollout status deployment/llm-worker -n swcp --timeout=120s || true
    echo "✓ Restored LLM worker mode on cluster."

    echo "=== Running Warmup Submissions (3 requests) after rollout ==="
    docker run --rm $DOCKER_TTY \
      --network host \
      -v "$ROOT/benchmarks/results:/app/results" \
      swcp-benchmarks:latest warmup --count 3 --target-url "$TARGET_URL" || true
    drain_pipeline
  fi
}

on_exit() {
  cleanup_mock
  cleanup_monitoring_tunnel
}
trap on_exit EXIT INT TERM

init_local_kubeconfig
setup_monitoring_endpoints
measure_inter_node_rtt
sync_live_vllm_metadata_env

RESTORE_SEQS=$(read_env_var "VLLM_MAX_NUM_SEQS" "4")
RESTORE_THRESHOLD=$(read_env_var "VLLM_OVERFLOW_THRESHOLD" "$RESTORE_SEQS")
RESTORE_MAX_ACK=$(read_env_var "LLM_LOCAL_MAX_ACK_PENDING" "$((RESTORE_SEQS * 2))")
RESTORE_OVERFLOW_URL="http://local-llm-overflow.swcp.svc.cluster.local:8080"

echo "=== Building SWCP Benchmark Container (swcp-benchmarks:latest) ==="
docker build -t swcp-benchmarks:latest -f benchmarks/Dockerfile benchmarks/

DOCKER_TTY=""
if [ -t 0 ]; then
  DOCKER_TTY="-it"
fi

if [ "$IS_MOCK_SUITE" -eq 1 ] || [ "$IS_AZURE_MOCK_SUITE" -eq 1 ]; then
  LLM_PATCH=""
  if [ "$IS_MOCK_SUITE" -eq 1 ]; then
    MOCK_ACTIVE=1
    echo ""
    echo "=== Enabling Infinite GPU (Mock LLM) Mode on Cluster ==="
    LLM_PATCH+='"LocalLlm__MockEnabled":"true","LocalLlm__MockLatencyMs":"5","LocalLlm__MaxConcurrent":"64","LocalLlm__MaxAckPending":"128",'
  fi
  if [ "$IS_AZURE_MOCK_SUITE" -eq 1 ]; then
    AZURE_MOCK_ACTIVE=1
    echo ""
    echo "=== Ensuring DeBERTa Routing Is Active (Clearing Routing__ForceTarget) ==="
    CURRENT_FORCE=$(run_kubectl get configmap core-api-config -n swcp -o jsonpath='{.data.Routing__ForceTarget}' 2>/dev/null || true)
    POD_FORCE=$(run_kubectl exec deployment/core-api -n swcp -- sh -c 'printf %s "${Routing__ForceTarget:-}"' 2>/dev/null || true)
    if [ -n "$CURRENT_FORCE" ] || [ -n "$POD_FORCE" ]; then
      run_kubectl patch configmap core-api-config -n swcp --type=merge -p '{"data":{"Routing__ForceTarget":""}}'
      run_kubectl rollout restart deployment/core-api -n swcp
      run_kubectl rollout status deployment/core-api -n swcp --timeout=120s
      echo "✓ Cleared Routing__ForceTarget and restarted core-api."
    else
      echo "✓ Routing__ForceTarget is already inactive on core-api."
    fi

    echo "=== Enabling LogNormal Simulated Azure Mode on Cluster (mu=7.8001, sigma=0.2603, 1400..6000 ms) ==="
    LLM_PATCH+='"AzureAIFoundry__MockEnabled":"true","AzureAIFoundry__MockLogMean":"7.8001","AzureAIFoundry__MockLogStdDev":"0.2603","AzureAIFoundry__MockMinMs":"1400","AzureAIFoundry__MockMaxMs":"6000",'
  fi

  run_kubectl patch configmap llm-worker-config -n swcp --type=merge -p "{\"data\":{${LLM_PATCH%,}}}"
  run_kubectl rollout restart deployment/llm-worker -n swcp
  run_kubectl rollout status deployment/llm-worker -n swcp --timeout=120s
  echo "✓ Mock LLM settings active on llm-worker."

  echo "=== Running Warmup Submissions (3 requests) after rollout ==="
  docker run --rm $DOCKER_TTY \
    --network host \
    -v "$ROOT/benchmarks/results:/app/results" \
    swcp-benchmarks:latest warmup --count 3 --target-url "$TARGET_URL" || true
fi

# Drain prior work and ensure worker node starts un-warmed before running a benchmark suite
drain_pipeline
if [ "$IS_RUN_CMD" -eq 1 ] && [ "$SKIP_WORKER_COOLDOWN" -eq 0 ]; then
  wait_for_worker_baseline
fi

echo "=== Running SWCP Benchmarks (target=$TARGET_URL${SWCP_CONTROL_SSH:+, ssh=$SWCP_CONTROL_SSH}) ==="
docker run --rm $DOCKER_TTY \
  --network host \
  ${PROMETHEUS_URL:+-e PROMETHEUS_URL="$PROMETHEUS_URL"} \
  ${LOKI_URL:+-e LOKI_URL="$LOKI_URL"} \
  ${INTER_NODE_RTT_MS:+-e INTER_NODE_RTT_MS="$INTER_NODE_RTT_MS"} \
  ${LLM_MODEL_NAME:+-e LLM_MODEL_NAME="$LLM_MODEL_NAME"} \
  ${VLLM_GPU_MEMORY_UTILIZATION:+-e VLLM_GPU_MEMORY_UTILIZATION="$VLLM_GPU_MEMORY_UTILIZATION"} \
  ${VLLM_MAX_NUM_SEQS:+-e VLLM_MAX_NUM_SEQS="$VLLM_MAX_NUM_SEQS"} \
  ${VLLM_KV_CACHE_DTYPE:+-e VLLM_KV_CACHE_DTYPE="$VLLM_KV_CACHE_DTYPE"} \
  -v "$ROOT/benchmarks/results:/app/results" \
  swcp-benchmarks:latest "${CONTAINER_ARGS[@]}"

# Drain work after test
drain_pipeline
