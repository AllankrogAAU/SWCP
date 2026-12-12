[CmdletBinding()]
param(
    [string]$ApiBaseUrl = "http://localhost:5170",
    [string]$NatsMonitorUrl = "http://localhost:8222",
    [int]$TimeoutSeconds = 600
)

$ErrorActionPreference = "Stop"
$apiBase = $ApiBaseUrl.TrimEnd("/")
$natsMonitor = $NatsMonitorUrl.TrimEnd("/")
$testResults = [System.Collections.Generic.List[object]]::new()

function Invoke-Compose {
    param([Parameter(Mandatory = $true)][string[]]$ComposeArgs)

    $output = & docker compose @ComposeArgs 2>&1
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "docker compose $($ComposeArgs -join ' ') failed (exit $exitCode): $($output -join "`n")"
    }

    return ($output -join "`n").Trim()
}

function Assert-True {
    param([bool]$Condition, [string]$Message)
    if (-not $Condition) {
        throw $Message
    }
}

function Get-StreamInfo {
    param([Parameter(Mandatory = $true)][string]$StreamName)

    $jsz = Invoke-RestMethod -Uri "$natsMonitor/jsz?accounts=true&streams=true&consumers=true" -TimeoutSec 5
    foreach ($account in @($jsz.account_details)) {
        foreach ($stream in @($account.stream_detail)) {
            if ($stream.name -eq $StreamName) {
                return $stream
            }
        }
    }

    throw "JetStream stream '$StreamName' was not found in the monitoring response."
}

function Get-StreamMessageCount {
    param([Parameter(Mandatory = $true)][string]$StreamName)
    return [long](Get-StreamInfo -StreamName $StreamName).state.messages
}

function Publish-NatsMessage {
    param(
        [Parameter(Mandatory = $true)][string]$Subject,
        [Parameter(Mandatory = $true)][string]$MessageId,
        [Parameter(Mandatory = $true)][string]$Payload
    )

    $null = Invoke-Compose @(
        "run", "--rm", "--no-deps", "--entrypoint", "nats", "sandbox-streams",
        "--server", "nats://nats:4222", "pub", $Subject,
        "--header", "Nats-Msg-Id: $MessageId", $Payload
    )
}

function Wait-ForStreamCount {
    param(
        [string]$StreamName,
        [long]$ExpectedAtLeast,
        [int]$Seconds = 30
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        if ((Get-StreamMessageCount -StreamName $StreamName) -ge $ExpectedAtLeast) {
            return
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)

    throw "Timed out waiting for $StreamName to reach $ExpectedAtLeast messages."
}

function Invoke-Psql {
    param([Parameter(Mandatory = $true)][string]$Sql)

    $output = Invoke-Compose @(
        "exec", "-T", "db", "sh", "-lc",
        'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Atc "$1"',
        "e2e", $Sql
    )
    return $output.Trim()
}

function Get-DatabaseSubmission {
    param([Parameter(Mandatory = $true)][Guid]$SubmissionId)

    $sql = @"
SELECT json_build_object(
    'status', "Status"::text,
    'llmBackend', "LlmBackend",
    'sandboxOutput', "SandboxOutputJson",
    'llmFeedback', "LlmFeedback",
    'taskSolved', "TaskSolved",
    'errorMessage', "ErrorMessage",
    'retryCount', "RetryCount"
)::text
FROM "Submissions"
WHERE "Id" = '$SubmissionId'::uuid;
"@
    $json = Invoke-Psql -Sql $sql
    if ([string]::IsNullOrWhiteSpace($json)) {
        return $null
    }
    return $json | ConvertFrom-Json
}

function Wait-ForTerminalSubmission {
    param(
        [Parameter(Mandatory = $true)][string]$Token,
        [Parameter(Mandatory = $true)][Guid]$SubmissionId,
        [int]$Seconds = $TimeoutSeconds
    )

    $seenStates = [System.Collections.Generic.List[string]]::new()
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $httpRow = Invoke-RestMethod -Uri "$apiBase/api/submissions/$SubmissionId" `
            -Headers @{ Authorization = "Bearer $Token" } `
            -TimeoutSec 10
        $row = Get-DatabaseSubmission -SubmissionId $SubmissionId
        if ($null -eq $row) {
            throw "Submission $SubmissionId is missing from PostgreSQL."
        }
        if ($seenStates.Count -eq 0 -or $seenStates[$seenStates.Count - 1] -ne $row.status) {
            $seenStates.Add([string]$row.status)
        }
        if ($row.status -in @("COMPLETED", "FAILED")) {
            if ($httpRow.status -ne $row.status) {
                throw "Submission $SubmissionId final HTTP status '$($httpRow.status)' differs from PostgreSQL '$($row.status)'."
            }
            return [pscustomobject]@{
                Row = $row
                HttpRow = $httpRow
                SeenStates = @($seenStates)
            }
        }
        Start-Sleep -Milliseconds 200
    } while ([DateTime]::UtcNow -lt $deadline)

    throw "Submission $SubmissionId did not reach a terminal state within $Seconds seconds. Observed: $($seenStates -join ' -> ')"
}

function Submit-And-Wait {
    param(
        [string]$Token,
        [Guid]$AssignmentId,
        [string]$Source,
        [string]$Action = "submit",
        [string]$Backend = "routing",
        [string]$StandardInput = "",
        [int]$Seconds = $TimeoutSeconds
    )

    $body = @{
        assignmentId = $AssignmentId
        sourceCode = $Source
        llmBackend = $Backend
        action = $Action
        standardInput = $StandardInput
    } | ConvertTo-Json -Depth 10 -Compress

    $accepted = Invoke-RestMethod -Method Post `
        -Uri "$apiBase/api/submissions/" `
        -Headers @{ Authorization = "Bearer $Token" } `
        -ContentType "application/json" `
        -Body $body `
        -TimeoutSec 30

    $id = [Guid]$accepted.submissionId
    $result = Wait-ForTerminalSubmission -Token $Token -SubmissionId $id -Seconds $Seconds
    return [pscustomobject]@{
        SubmissionId = $id
        Row = $result.Row
        HttpRow = $result.HttpRow
        SeenStates = $result.SeenStates
    }
}

function Record-TestResult {
    param(
        [string]$Name,
        [Guid]$SubmissionId,
        [string]$Expected,
        [string]$Observed,
        [string[]]$SeenStates,
        [string]$Detail
    )

    $testResults.Add([pscustomobject]@{
        Test = $Name
        SubmissionId = $SubmissionId
        Expected = $Expected
        Observed = $Observed
        PostgreSqlStatesObserved = $SeenStates
        Detail = $Detail
    })
}

try {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
        throw "Docker CLI is not installed or not on PATH."
    }

    $null = & docker info 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Docker Engine is unavailable. Start Docker Desktop with the Linux container engine, then rerun this script."
    }

    $composeState = Invoke-Compose @("ps", "--format", "{{.Service}}|{{.State}}")
    $runningServices = @{}
    foreach ($line in ($composeState -split "`r?`n")) {
        $parts = $line -split "\|", 2
        if ($parts.Count -eq 2) {
            $runningServices[$parts[0]] = $parts[1].Trim().ToLowerInvariant()
        }
    }

    $requiredServices = @("nats", "db", "core-api", "api", "c-sandbox-worker", "deberta-router", "llm-worker")
    $missingServices = @($requiredServices | Where-Object {
        -not $runningServices.ContainsKey($_) -or $runningServices[$_] -ne "running"
    })
    if ($missingServices.Count -gt 0) {
        throw "Required Compose services are not running: $($missingServices -join ', '). Start them with 'docker compose up -d --build'."
    }

    $null = Invoke-RestMethod -Uri "$natsMonitor/healthz" -TimeoutSec 5

    $requiredStreams = @(
        "SANDBOX_TASKS", "SANDBOX_RESULTS", "ROUTING_TASKS", "ROUTING_RESULTS",
        "LLM_TASKS", "LLM_RESULTS", "SANDBOX_TASKS_DLQ", "LLM_TASKS_DLQ"
    )
    $streamInventory = foreach ($streamName in $requiredStreams) {
        $info = Get-StreamInfo -StreamName $streamName
        [pscustomobject]@{
            Stream = $streamName
            Subjects = @($info.config.subjects)
            Messages = [long]$info.state.messages
            Consumers = [long]$info.state.consumers
            DuplicateWindow = $info.config.duplicate_window
        }
    }

    $username = "e2e_" + ([Guid]::NewGuid().ToString("N").Substring(0, 20))
    $password = [Guid]::NewGuid().ToString("N") + "Aa1!"
    $registerBody = @{ username = $username; password = $password } | ConvertTo-Json -Compress
    $null = Invoke-RestMethod -Method Post `
        -Uri "$apiBase/api/auth/register" `
        -ContentType "application/json" `
        -Body $registerBody `
        -TimeoutSec 30
    $loginBody = @{ username = $username; password = $password } | ConvertTo-Json -Compress
    $login = Invoke-RestMethod -Method Post `
        -Uri "$apiBase/api/auth/login" `
        -ContentType "application/json" `
        -Body $loginBody `
        -TimeoutSec 30
    $token = [string]$login.accessToken
    Assert-True (-not [string]::IsNullOrWhiteSpace($token)) "Login did not return an access token."

    $assignmentId = [Guid]"a4444444-4444-4444-8444-444444444444"
    $assignments = Invoke-RestMethod -Uri "$apiBase/api/assignments/" `
        -Headers @{ Authorization = "Bearer $token" } `
        -TimeoutSec 30
    Assert-True (@($assignments | Where-Object { [Guid]$_.id -eq $assignmentId }).Count -eq 1) `
        "Seeded 'Add Two Integers' assignment is missing; enable development/sample assignment seeding."

    $sandboxDlqBefore = Get-StreamMessageCount -StreamName "SANDBOX_TASKS_DLQ"
    $poisonId = "e2e-poison-" + [Guid]::NewGuid().ToString("N")
    Publish-NatsMessage -Subject "sandbox.tasks" -MessageId $poisonId -Payload '{"poison":'
    Wait-ForStreamCount -StreamName "SANDBOX_TASKS_DLQ" -ExpectedAtLeast ($sandboxDlqBefore + 1)
    $sandboxDlqAfterFirst = Get-StreamMessageCount -StreamName "SANDBOX_TASKS_DLQ"
    Assert-True ($sandboxDlqAfterFirst -eq ($sandboxDlqBefore + 1)) "Malformed sandbox task did not produce exactly one DLQ message."
    Publish-NatsMessage -Subject "sandbox.tasks" -MessageId $poisonId -Payload '{"poison":'
    Start-Sleep -Seconds 2
    $sandboxDlqAfterDuplicate = Get-StreamMessageCount -StreamName "SANDBOX_TASKS_DLQ"
    Assert-True ($sandboxDlqAfterDuplicate -eq $sandboxDlqAfterFirst) "Duplicate Nats-Msg-Id caused a second sandbox DLQ message."
    $testResults.Add([pscustomobject]@{
        Test = "Sandbox malformed payload DLQ and JetStream deduplication"
        SubmissionId = $null
        Expected = "one DLQ copy for duplicate Nats-Msg-Id"
        Observed = "DLQ messages $sandboxDlqBefore -> $sandboxDlqAfterDuplicate"
        PostgreSqlStatesObserved = @()
        Detail = "Original poison task was acknowledged; duplicate publication was suppressed."
    })

    $llmDlqBefore = Get-StreamMessageCount -StreamName "LLM_TASKS_DLQ"
    Publish-NatsMessage -Subject "llm.tasks.local" `
        -MessageId ("e2e-llm-poison-" + [Guid]::NewGuid().ToString("N")) `
        -Payload '{"poison":'
    Wait-ForStreamCount -StreamName "LLM_TASKS_DLQ" -ExpectedAtLeast ($llmDlqBefore + 1)
    $llmDlqAfter = Get-StreamMessageCount -StreamName "LLM_TASKS_DLQ"
    Assert-True ($llmDlqAfter -eq ($llmDlqBefore + 1)) "Malformed LLM task did not produce exactly one DLQ message."
    $testResults.Add([pscustomobject]@{
        Test = "LLM malformed payload DLQ"
        SubmissionId = $null
        Expected = "one new LLM_TASKS_DLQ message"
        Observed = "DLQ messages $llmDlqBefore -> $llmDlqAfter"
        PostgreSqlStatesObserved = @()
        Detail = "No submission ID was present; database state is not associated with this poison message."
    })

    $validAddProgram = @'
#include <stdio.h>
int main(void) {
    int left, right;
    if (scanf("%d %d", &left, &right) != 2) return 2;
    printf("%d\n", left + right);
    return 0;
}
'@
    $happy = Submit-And-Wait -Token $token -AssignmentId $assignmentId -Source $validAddProgram
    $happyOutput = $happy.Row.sandboxOutput
    $happyPassed = @($happyOutput.testResults).Count -eq 2 -and
        @($happyOutput.testResults | Where-Object { -not $_.passed }).Count -eq 0
    Assert-True ($happy.Row.status -eq "COMPLETED") "Happy-path submission did not complete in PostgreSQL."
    Assert-True ($happyOutput.compilation.success -eq $true) "Happy-path C program did not compile."
    Assert-True $happyPassed "Happy-path deterministic test cases did not all pass."
    Assert-True (-not [string]::IsNullOrWhiteSpace([string]$happy.Row.llmFeedback)) "Routed LLM feedback is empty."
    Assert-True ($happy.Row.taskSolved -eq $true) "LLM verdict was not taskSolved=true for the passing solution."
    Assert-True ($happy.Row.llmBackend -in @("azure", "local")) "Routing did not resolve to an Azure or local LLM backend."
    Record-TestResult -Name "Valid C, deterministic tests, router and LLM" `
        -SubmissionId $happy.SubmissionId `
        -Expected "COMPLETED; compile succeeds; both tests pass; taskSolved=true; LLM feedback exists" `
        -Observed "$($happy.Row.status); backend=$($happy.Row.llmBackend); taskSolved=$($happy.Row.taskSolved)" `
        -SeenStates $happy.SeenStates `
        -Detail "PostgreSQL sandbox result persisted; LLM feedback length=$(([string]$happy.Row.llmFeedback).Length)."

    $syntaxError = @'
#include <stdio.h>
int main(void) {
    printf("broken" ;
    return 0;
}
'@
    $compileFailure = Submit-And-Wait -Token $token -AssignmentId $assignmentId -Source $syntaxError
    Assert-True ($compileFailure.Row.status -eq "COMPLETED") "Compile-failure submission did not reach its current terminal result state."
    Assert-True ($compileFailure.Row.sandboxOutput.compilation.success -eq $false) "Invalid C source unexpectedly compiled."
    Assert-True (-not [string]::IsNullOrWhiteSpace([string]$compileFailure.Row.llmFeedback)) "Compile-failure feedback is empty."
    Assert-True ($null -eq $compileFailure.Row.taskSolved) "Compile failure should not retain an LLM solved verdict."
    Record-TestResult -Name "Syntax/compile failure with feedback" `
        -SubmissionId $compileFailure.SubmissionId `
        -Expected "COMPLETED with compilation.success=false, feedback present, taskSolved=null" `
        -Observed "$($compileFailure.Row.status); compilation.success=$($compileFailure.Row.sandboxOutput.compilation.success); taskSolved=$($compileFailure.Row.taskSolved)" `
        -SeenStates $compileFailure.SeenStates `
        -Detail "A compile failure is represented in sandbox output and LLM feedback; submission status is terminal COMPLETED."

    $runtimeCrash = @'
int main(void) {
    volatile int *pointer = (volatile int *)0;
    *pointer = 1;
    return 0;
}
'@
    $crash = Submit-And-Wait -Token $token -AssignmentId $assignmentId -Source $runtimeCrash
    $failedRuns = @($crash.Row.sandboxOutput.testResults | Where-Object {
        -not $_.passed -and ($_.exitCode -lt 0 -or $_.exitCode -gt 128)
    })
    Assert-True ($crash.Row.status -eq "COMPLETED") "Runtime-crash submission did not reach a terminal result state."
    Assert-True ($crash.Row.sandboxOutput.compilation.success -eq $true) "Runtime-crash test did not compile."
    Assert-True ($failedRuns.Count -gt 0) "Runtime crash was not represented by a failing test with a signal-like exit code."
    Assert-True (-not [string]::IsNullOrWhiteSpace([string]$crash.Row.llmFeedback)) "Runtime-crash feedback is empty."
    Record-TestResult -Name "Runtime crash with feedback" `
        -SubmissionId $crash.SubmissionId `
        -Expected "COMPLETED with compile success, abnormal test exit, feedback present" `
        -Observed "$($crash.Row.status); failed signal-like tests=$($failedRuns.Count)" `
        -SeenStates $crash.SeenStates `
        -Detail "C code executed only by the configured sandbox worker; no host execution."

    $deterministicProgram = @'
#include <stdio.h>
int main(void) {
    int left, right;
    int unused = 0;
    if (scanf("%d %d", &left, &right) != 2) return 2;
    printf("%d\n", left + right);
    return 0;
}
'@
    $subsequent = Submit-And-Wait -Token $token -AssignmentId $assignmentId `
        -Source $deterministicProgram -Action "run" -Backend "azure" -StandardInput "2 3`n"
    $runOutput = $subsequent.Row.sandboxOutput
    Assert-True ($subsequent.Row.status -eq "COMPLETED") "Valid submission after poison/DLQ tests did not complete."
    Assert-True ($runOutput.compilation.success -eq $true) "Post-DLQ valid submission failed to compile."
    Assert-True (@($runOutput.testResults).Count -eq 1 -and $runOutput.testResults[0].passed) "Post-DLQ deterministic run did not pass."
    Assert-True ($runOutput.testResults[0].stdout -eq "5`n") "Post-DLQ deterministic run returned an unexpected output."
    Assert-True (@($runOutput.staticAnalysis).Count -gt 0) "Expected cppcheck to report the deliberate unused variable."
    Record-TestResult -Name "Valid sandbox run after DLQ poison messages" `
        -SubmissionId $subsequent.SubmissionId `
        -Expected "COMPLETED; GCC compile; cppcheck warning; gVisor run returns 5" `
        -Observed "$($subsequent.Row.status); output=$($runOutput.testResults[0].stdout.Trim()); cppcheck warnings=$(@($runOutput.staticAnalysis).Count)" `
        -SeenStates $subsequent.SeenStates `
        -Detail "Confirms GCC/cppcheck/gVisor evaluation and subsequent queue progress after poison messages."

    [pscustomobject]@{
        Status = "PASSED"
        TestAccount = $username
        Tests = @($testResults)
        JetStreamStreams = @($streamInventory)
        Note = "The generated E2E user and submissions remain in PostgreSQL for inspection."
    } | ConvertTo-Json -Depth 12
}
catch {
    if ($testResults.Count -gt 0) {
        $testResults | ConvertTo-Json -Depth 12
    }
    Write-Host "E2E FAILED/BLOCKED: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
