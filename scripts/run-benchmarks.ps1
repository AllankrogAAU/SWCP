<#
.SYNOPSIS
    Runs the SWCP benchmark suite locally on Windows or remotely against a Kubernetes cluster.
.DESCRIPTION
    Supports both on-cluster execution and off-cluster remote execution via
    --ssh-host <user@control-node> (with out-of-band kubectl + monitoring tunnels).
.EXAMPLE
    .\scripts\run-benchmarks.ps1 smoke-test --ssh-host school-project-pc
.EXAMPLE
    .\scripts\run-benchmarks.ps1 run --suite ramp_capacity --ssh-host school-project-pc
.EXAMPLE
    .\scripts\run-benchmarks.ps1 run --suite infinite_gpu --ssh-host school-project-pc
#>
$ErrorActionPreference = "Stop"
$ROOT = (Resolve-Path "$PSScriptRoot\..").Path
Set-Location $ROOT

. "$PSScriptRoot\lib-benchmark-cluster.ps1"

$ResultsDir = Join-Path $ROOT "benchmarks\results"
if (-not (Test-Path $ResultsDir)) {
    New-Item -ItemType Directory -Path $ResultsDir -Force | Out-Null
}

$IsMockSuite = $false
$IsAzureMockSuite = $false
$AzureMockDisabled = $false
$IsRunCmd = $false
$HasHelp = $false
$SkipWorkerCooldown = $false
$TargetUrl = "http://localhost"
$TargetUrlSet = $false
$CliArgs = @()

$rawArgs = @($args)
$idx = 0
while ($idx -lt $rawArgs.Count) {
    $arg = $rawArgs[$idx]
    if ($arg -eq '--skip-worker-cooldown') {
        $SkipWorkerCooldown = $true
        $idx++
        continue
    }
    if ($arg -eq '--mock-azure') {
        $IsAzureMockSuite = $true
        $idx++
        continue
    }
    if ($arg -eq '--no-mock-azure') {
        $AzureMockDisabled = $true
        $idx++
        continue
    }
    if ($arg -eq '--ssh-host') {
        if ($idx + 1 -ge $rawArgs.Count) {
            Write-Error "--ssh-host requires an argument (e.g. user@control-node)"
            exit 1
        }
        $global:SWCP_CONTROL_SSH = $rawArgs[$idx + 1]
        $idx += 2
        continue
    }
    if ($arg -match '^--ssh-host=(.+)$') {
        $global:SWCP_CONTROL_SSH = $matches[1]
        $idx++
        continue
    }
    if ($arg -eq '--target-url') {
        $CliArgs += $arg
        if ($idx + 1 -lt $rawArgs.Count) {
            $TargetUrl = $rawArgs[$idx + 1]
            $TargetUrlSet = $true
            $CliArgs += $TargetUrl
            $idx += 2
            continue
        }
    }
    if ($arg -match '^--target-url=(.+)$') {
        $TargetUrl = $matches[1]
        $TargetUrlSet = $true
        $CliArgs += $arg
        $idx++
        continue
    }
    if ($arg -in @('-h', '--help')) {
        $HasHelp = $true
    }
    if ($arg -eq 'run') {
        $IsRunCmd = $true
    }
    if ($arg -in @('obj2_infinite_gpu', 'infinite_gpu', '--mock-llm')) {
        $IsMockSuite = $true
    }
    if ($arg -in @('sla_curve', 'obj4_sla_curve', 'obj1_bottleneck') -or $arg -match '^--suite=(sla_curve|obj4_sla_curve|obj1_bottleneck)$') {
        $IsAzureMockSuite = $true
    }

    if ($arg -is [array]) {
        $arg = ($arg -join ',')
    }
    $CliArgs += $arg
    $idx++
}

if ($env:SWCP_CONTROL_SSH -and -not $global:SWCP_CONTROL_SSH) {
    $global:SWCP_CONTROL_SSH = $env:SWCP_CONTROL_SSH
}

if ($global:SWCP_CONTROL_SSH -and -not $TargetUrlSet) {
    $resolvedHost = Resolve-SshHostAddress $global:SWCP_CONTROL_SSH
    $TargetUrl = "http://${resolvedHost}"
    if (-not $HasHelp) {
        $CliArgs += @("--target-url", $TargetUrl)
    }
} elseif ($TargetUrlSet) {
    $resolvedUrl = Resolve-TargetUrl $TargetUrl $global:SWCP_CONTROL_SSH
    if ($resolvedUrl -ne $TargetUrl) {
        $TargetUrl = $resolvedUrl
        for ($i = 0; $i -lt $CliArgs.Count; $i++) {
            if ($CliArgs[$i] -eq '--target-url' -and $i + 1 -lt $CliArgs.Count) {
                $CliArgs[$i + 1] = $TargetUrl
            } elseif ($CliArgs[$i] -match '^--target-url=') {
                $CliArgs[$i] = "--target-url=$TargetUrl"
            }
        }
    }
}

if ($HasHelp) {
    Invoke-BenchmarkCli --help
    exit 0
}

$mockActive = $false
$azureMockActive = $false
if ($AzureMockDisabled) {
    $IsAzureMockSuite = $false
}
$restoreSeqs = Get-RemoteEnvVar "VLLM_MAX_NUM_SEQS" "16"
$restoreThreshold = Get-RemoteEnvVar "VLLM_OVERFLOW_THRESHOLD" $restoreSeqs
$restoreMaxAck = Get-RemoteEnvVar "LLM_LOCAL_MAX_ACK_PENDING" "$([int]$restoreSeqs * 2)"
$restoreOverflowUrl = "http://local-llm-overflow.swcp.svc.cluster.local:8080"

try {
    Start-MonitoringTunnel
    Measure-InterNodeRtt
    Sync-LiveVllmMetadataEnv

    if ($IsMockSuite -or $IsAzureMockSuite) {
        $llmPatchData = @{}
        if ($IsMockSuite) {
            $mockActive = $true
            Write-Host ""
            Write-Host "=== Enabling Infinite GPU (Mock LLM) Mode on Cluster ===" -ForegroundColor Magenta
            $llmPatchData["LocalLlm__MockEnabled"] = "true"
            $llmPatchData["LocalLlm__MockLatencyMs"] = "5"
            $llmPatchData["LocalLlm__MaxConcurrent"] = "64"
            $llmPatchData["LocalLlm__MaxAckPending"] = "128"
        }
        if ($IsAzureMockSuite) {
            $azureMockActive = $true
            Write-Host ""
            Write-Host "=== Ensuring DeBERTa Routing Is Active (Clearing Routing__ForceTarget) ===" -ForegroundColor Magenta
            $currentForce = (Invoke-KubectlCapture get configmap core-api-config -n swcp -o 'jsonpath={.data.Routing__ForceTarget}')
            $podForce = (Invoke-KubectlCapture exec deployment/core-api -n swcp '--' sh -c 'printenv Routing__ForceTarget || true')
            if (-not [string]::IsNullOrWhiteSpace($currentForce) -or -not [string]::IsNullOrWhiteSpace($podForce)) {
                Invoke-Kubectl patch configmap core-api-config -n swcp --type=merge -p '{"data":{"Routing__ForceTarget":""}}'
                Invoke-Kubectl rollout restart deployment/core-api -n swcp
                Invoke-Kubectl rollout status deployment/core-api -n swcp --timeout=120s
                Write-Host "[OK] Cleared Routing__ForceTarget and restarted core-api." -ForegroundColor Green
            } else {
                Write-Host "[OK] Routing__ForceTarget is already inactive on core-api." -ForegroundColor Green
            }

            Write-Host "=== Enabling LogNormal Simulated Azure Mode on Cluster (mu=7.8001, sigma=0.2603, 1400..6000 ms) ===" -ForegroundColor Magenta
            $llmPatchData["AzureAIFoundry__MockEnabled"] = "true"
            $llmPatchData["AzureAIFoundry__MockLogMean"] = "7.8001"
            $llmPatchData["AzureAIFoundry__MockLogStdDev"] = "0.2603"
            $llmPatchData["AzureAIFoundry__MockMinMs"] = "1400"
            $llmPatchData["AzureAIFoundry__MockMaxMs"] = "6000"
        }

        $patchJson = @{ data = $llmPatchData } | ConvertTo-Json -Compress
        Invoke-Kubectl patch configmap llm-worker-config -n swcp --type=merge -p $patchJson
        Invoke-Kubectl rollout restart deployment/llm-worker -n swcp
        Invoke-Kubectl rollout status deployment/llm-worker -n swcp --timeout=120s
        Write-Host "[OK] Mock LLM settings active on llm-worker." -ForegroundColor Green

        Write-Host "=== Running Warmup Submissions (3 requests) after rollout ===" -ForegroundColor Cyan
        try {
            Invoke-BenchmarkCli warmup --count 3 --target-url $TargetUrl
        } catch {}
    }

    Wait-PipelineDrain
    if ($IsRunCmd -and -not $SkipWorkerCooldown) {
        Wait-WorkerBaseline
    }

    $targetDesc = "target=$TargetUrl"
    if ($global:SWCP_CONTROL_SSH) { $targetDesc += ", ssh=$global:SWCP_CONTROL_SSH" }
    Write-Host "=== Running SWCP Benchmarks ($targetDesc) ===" -ForegroundColor Green
    Invoke-BenchmarkCli @CliArgs

    Wait-PipelineDrain
}
finally {
    if ($mockActive -or $azureMockActive) {
        Write-Host ""
        Write-Host "=== Restoring Cluster LLM Mode ===" -ForegroundColor Magenta
        try {
            $restoreData = @{}
            if ($mockActive) {
                $restoreData["LocalLlm__MockEnabled"] = "false"
                $restoreData["LocalLlm__OverflowBaseUrl"] = $restoreOverflowUrl
                $restoreData["LocalLlm__PrimaryMaxConcurrent"] = "$restoreThreshold"
                $restoreData["LocalLlm__MaxConcurrent"] = "$restoreSeqs"
                $restoreData["LocalLlm__MaxAckPending"] = "$restoreMaxAck"
            }
            if ($azureMockActive) {
                $restoreData["AzureAIFoundry__MockEnabled"] = "false"
            }
            $restoreJson = @{ data = $restoreData } | ConvertTo-Json -Compress
            Invoke-Kubectl patch configmap llm-worker-config -n swcp --type=merge -p $restoreJson
            Invoke-Kubectl rollout restart deployment/llm-worker -n swcp
            Invoke-Kubectl rollout status deployment/llm-worker -n swcp --timeout=120s
            Write-Host "[OK] Restored LLM worker mode on cluster." -ForegroundColor Green

            Write-Host "=== Running Warmup Submissions (3 requests) after rollout ===" -ForegroundColor Cyan
            try {
                Invoke-BenchmarkCli warmup --count 3 --target-url $TargetUrl
            } catch {}
            Wait-PipelineDrain
        } catch {
            Write-Warning "Failed to restore LLM worker mode automatically: $_"
        }
    }
    Stop-MonitoringTunnel
}
