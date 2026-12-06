using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using llmWorker.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SWCP.Contracts;

namespace SWCP.Tests.Component;

public sealed class OutcomeMatrixTests : IClassFixture<CoreApiTestFixture>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private static readonly SandboxTestCase[] ConfiguredTestCases =
    [
        new("2 3\n", "5\n", 2000, 64),
        new("-4 9\n", "5\n", 2000, 64)
    ];

    private static readonly StaticAnalysisWarning SampleLintWarning =
        new(6, 9, "warning", "unused variable 'unusedCounter'");

    private readonly HttpClient _client;
    private readonly CoreApiTestFixture _fixture;

    public OutcomeMatrixTests(CoreApiTestFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.CreateClient();
    }

    private sealed record OutcomeExecutionResult(
        Guid SubmissionId,
        RoutingTask RoutingTask,
        LlmTask LlmTask,
        JsonElement PromptProjection,
        SubmissionResponse FinalResponse);

    private sealed class StubCompletionHttpClientFactory(string feedback, bool? modelTaskSolved) : IHttpClientFactory
    {
        private sealed class Handler(string body) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                });
        }

        public HttpClient CreateClient(string name)
        {
            var innerJson = JsonSerializer.Serialize(new { feedback, taskSolved = modelTaskSolved });
            var openAiEnvelope = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        finish_reason = "stop",
                        message = new { content = innerJson }
                    }
                },
                usage = new { prompt_tokens = 120, completion_tokens = 35, total_tokens = 155 }
            });
            return new HttpClient(new Handler(openAiEnvelope))
            {
                BaseAddress = new Uri("http://localhost:8080")
            };
        }
    }

    private static SandboxResult BuildOutcomeSandboxResult(
        string equivalenceClass,
        Guid submissionId,
        int abnormalExitCode = 139) =>
        equivalenceClass switch
        {
            "E1" => new SandboxResult(
                submissionId,
                new CompilationResult(false, "", "solution.c:4:12: error: expected ';' before 'return'", 1, 18),
                [],
                [],
                "compile_error"),

            "E2" => new SandboxResult(
                submissionId,
                new CompilationResult(true, "", "", 0, 20),
                [],
                [
                    new SandboxTestResult(true, "5\n", "", 0, 7, 1.4),
                    new SandboxTestResult(true, "5\n", "", 0, 9, 1.5)
                ],
                "success"),

            "E3" => new SandboxResult(
                submissionId,
                new CompilationResult(true, "", "", 0, 21),
                [SampleLintWarning],
                [
                    new SandboxTestResult(true, "5\n", "", 0, 7, 1.4),
                    new SandboxTestResult(true, "5\n", "", 0, 9, 1.5)
                ],
                "success"),

            "E4" => new SandboxResult(
                submissionId,
                new CompilationResult(true, "", "", 0, 19),
                [],
                [
                    new SandboxTestResult(true, "5\n", "", 0, 6, 1.3),
                    new SandboxTestResult(false, "13\n", "", 0, 8, 1.4)
                ],
                "success"),

            "E5" => new SandboxResult(
                submissionId,
                new CompilationResult(true, "", "", 0, 19),
                [SampleLintWarning],
                [
                    new SandboxTestResult(true, "5\n", "", 0, 6, 1.3),
                    new SandboxTestResult(false, "13\n", "", 0, 8, 1.4)
                ],
                "success"),

            "E6" => new SandboxResult(
                submissionId,
                new CompilationResult(true, "", "", 0, 19),
                [],
                [
                    new SandboxTestResult(true, "5\n", "", 0, 6, 1.3),
                    new SandboxTestResult(false, "partial\n", "AddressSanitizer: SEGV on unknown address", abnormalExitCode, 5, 1.8)
                ],
                "success"),

            "E7" => new SandboxResult(
                submissionId,
                new CompilationResult(true, "", "", 0, 19),
                [SampleLintWarning],
                [
                    new SandboxTestResult(true, "5\n", "", 0, 6, 1.3),
                    new SandboxTestResult(false, "partial\n", "AddressSanitizer: SEGV on unknown address", abnormalExitCode, 5, 1.8)
                ],
                "success"),

            "E8" => new SandboxResult(
                submissionId,
                new CompilationResult(true, "", "", 0, 20),
                [],
                [
                    new SandboxTestResult(true, "5\n", "", 0, 6, 1.3),
                    new SandboxTestResult(false, "", "", 124, 2000, null)
                ],
                "run_timeout"),

            "E9" => new SandboxResult(
                submissionId,
                new CompilationResult(true, "", "", 0, 20),
                [SampleLintWarning],
                [
                    new SandboxTestResult(true, "5\n", "", 0, 6, 1.3),
                    new SandboxTestResult(false, "", "", 124, 2000, null)
                ],
                "run_timeout"),

            _ => throw new ArgumentOutOfRangeException(nameof(equivalenceClass))
        };

    private static JsonElement ExtractSandboxPromptProjection(string userPrompt)
    {
        const string marker = "may come from a successful test.\n";
        var markerIndex = userPrompt.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(markerIndex >= 0, "UserPrompt did not contain sandbox summary header.");
        var jsonSlice = userPrompt[(markerIndex + marker.Length)..];
        using var document = JsonDocument.Parse(jsonSlice);
        return document.RootElement.Clone();
    }

    private async Task<OutcomeExecutionResult> ExercisePipelineForOutcomeAsync(
        string equivalenceClass,
        string action = "submit",
        bool? modelTaskSolved = true,
        int abnormalExitCode = 139)
    {
        var student = await _fixture.SeedUserAsync($"student_{equivalenceClass}_{Guid.NewGuid():N}"[..24], "Password123!", UserRole.Student);
        var assignment = await _fixture.SeedAssignmentAsync(
            $"Add Two Integers ({equivalenceClass})",
            "Check negative and positive integer addition.",
            ConfiguredTestCases);
        var token = _fixture.GenerateJwt(student);

        var route = action == "hint" ? "/api/submissions/hint" : "/api/submissions";
        using var createReq = new HttpRequestMessage(HttpMethod.Post, route);
        createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        createReq.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "#include <stdio.h>\nint main(void) { return 0; }",
            "routing",
            action));

        var createResp = await _client.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.Accepted, createResp.StatusCode);
        var accepted = await createResp.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);
        Assert.Equal(SubmissionStatus.SANDBOX_QUEUED, accepted.Status);

        var sandboxTask = Assert.Single(_fixture.TaskPublisher.PublishedSandboxTasks, t => t.SubmissionId == accepted.SubmissionId);
        var traceParent = Assert.IsType<string>(sandboxTask.TraceParent);
        var traceParts = traceParent.Split('-');
        Assert.Equal(4, traceParts.Length);
        Assert.Matches("^[0-9a-f]{32}$", traceParts[1]);
        var sandboxResult = BuildOutcomeSandboxResult(equivalenceClass, accepted.SubmissionId, abnormalExitCode);

        var sandboxConsumer = new SandboxResultConsumer(
            NullLogger<SandboxResultConsumer>.Instance,
            null!,
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.TaskPublisher,
            _fixture.SubmissionEvents);

        await sandboxConsumer.ProcessResultAsync(sandboxResult, sandboxTask.TraceParent, CancellationToken.None);

        using (var afterSandboxScope = _fixture.Services.CreateScope())
        {
            var db = afterSandboxScope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var subAfterSandbox = await db.Submissions.AsNoTracking().SingleAsync(s => s.Id == accepted.SubmissionId);
            Assert.Equal(SubmissionStatus.ROUTING_QUEUED, subAfterSandbox.Status);
            Assert.NotNull(subAfterSandbox.SandboxOutputJson);
        }

        var routingTask = Assert.Single(_fixture.TaskPublisher.PublishedRoutingTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.Equal(traceParent, routingTask.TraceParent);
        Assert.DoesNotContain(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);

        var routingConsumer = new RoutingResultConsumer(
            NullLogger<RoutingResultConsumer>.Instance,
            null!,
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.TaskPublisher,
            _fixture.SubmissionEvents);

        var routingResult = new RoutingResult(accepted.SubmissionId, "local");
        await routingConsumer.ProcessResultAsync(routingResult, sandboxTask.TraceParent, CancellationToken.None);

        using (var afterRoutingScope = _fixture.Services.CreateScope())
        {
            var db = afterRoutingScope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var subAfterRouting = await db.Submissions.AsNoTracking().SingleAsync(s => s.Id == accepted.SubmissionId);
            Assert.Equal(SubmissionStatus.LLM_QUEUED, subAfterRouting.Status);
            Assert.Equal("local", subAfterRouting.LlmBackend);
        }

        var llmTask = Assert.Single(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.Equal(traceParent, llmTask.TraceParent);
        Assert.Equal(action, llmTask.EvaluationMode);

        var expectedFeedback = $"Guidance for {equivalenceClass} ({action}).";
        var processorConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LocalLlm:ModelName"] = "test-tutor-model" })
            .Build();
        var llmProcessor = new LlmTaskProcessor(processorConfig, new StubCompletionHttpClientFactory(expectedFeedback, modelTaskSolved));
        var completion = await llmProcessor.CompleteAsync(llmTask, CancellationToken.None);

        var llmConsumer = new LlmResultConsumer(
            NullLogger<LlmResultConsumer>.Instance,
            null!,
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.SubmissionEvents);

        var llmResult = new LlmResult(
            accepted.SubmissionId,
            "success",
            completion.FeedbackMarkdown,
            completion.TokenUsage,
            null,
            completion.TaskSolved);
        await llmConsumer.ProcessResultAsync(llmResult, sandboxTask.TraceParent, CancellationToken.None);

        await sandboxConsumer.ProcessResultAsync(sandboxResult, sandboxTask.TraceParent, CancellationToken.None);
        await routingConsumer.ProcessResultAsync(routingResult, sandboxTask.TraceParent, CancellationToken.None);
        await llmConsumer.ProcessResultAsync(llmResult, sandboxTask.TraceParent, CancellationToken.None);

        Assert.Equal(1, _fixture.TaskPublisher.PublishedSandboxTasks.Count(t => t.SubmissionId == accepted.SubmissionId));
        Assert.Equal(1, _fixture.TaskPublisher.PublishedRoutingTasks.Count(t => t.SubmissionId == accepted.SubmissionId));
        Assert.Equal(1, _fixture.TaskPublisher.PublishedLlmTasks.Count(t => t.SubmissionId == accepted.SubmissionId));

        var terminalNotifications = _fixture.SubmissionEvents.PublishedNotifications
            .Where(n => n.SubmissionId == accepted.SubmissionId && n.EventType is "completed" or "failed")
            .ToList();
        var terminalNotification = Assert.Single(terminalNotifications);
        Assert.Equal("completed", terminalNotification.EventType);
        var terminalEvent = Assert.Single(
            _fixture.SubmissionEvents.PublishedEvents,
            item => item.Notification.SubmissionId == accepted.SubmissionId &&
                item.Notification.EventType is "completed" or "failed");
        Assert.Equal(traceParent, terminalEvent.TraceParent);

        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"/api/submissions/{accepted.SubmissionId}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var getResp = await _client.SendAsync(getReq);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        var finalResponse = await getResp.Content.ReadFromJsonAsync<SubmissionResponse>(JsonOptions);
        Assert.NotNull(finalResponse);
        Assert.Equal(SubmissionStatus.COMPLETED, finalResponse.Status);
        Assert.Equal(action, finalResponse.Action);
        Assert.Equal("local", finalResponse.LlmBackend);
        Assert.Equal(expectedFeedback, finalResponse.LlmFeedback);
        Assert.Null(finalResponse.ErrorMessage);
        Assert.NotNull(finalResponse.SandboxOutput);

        return new OutcomeExecutionResult(
            accepted.SubmissionId,
            routingTask,
            llmTask,
            ExtractSandboxPromptProjection(llmTask.UserPrompt),
            finalResponse);
    }

    private static void AssertLintAbsent(JsonElement projection) =>
        Assert.False(projection.TryGetProperty("staticAnalysis", out _));

    private static void AssertLintWarningPresent(JsonElement projection)
    {
        Assert.True(projection.TryGetProperty("staticAnalysis", out var lintArray));
        var warning = Assert.Single(lintArray.EnumerateArray());
        Assert.Equal(SampleLintWarning.Line, warning.GetProperty("line").GetInt32());
        Assert.Equal(SampleLintWarning.Severity, warning.GetProperty("severity").GetString());
        Assert.Equal(SampleLintWarning.Message, warning.GetProperty("message").GetString());
    }

    [Fact]
    public async Task E1_CompileFails_PassesCompilerDiagnosticsAndClearsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E1", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.CompileError, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.True(outcome.LlmTask.SandboxFailed);
        Assert.Contains("Set taskSolved to null.", outcome.LlmTask.SystemPrompt);

        var compilation = outcome.PromptProjection.GetProperty("compilation");
        Assert.False(compilation.GetProperty("success").GetBoolean());
        Assert.Contains("expected ';' before 'return'", compilation.GetProperty("stderr").GetString());
        AssertLintAbsent(outcome.PromptProjection);

        var tests = outcome.PromptProjection.GetProperty("tests");
        Assert.Equal(0, tests.GetProperty("total").GetInt32());
        Assert.Empty(tests.GetProperty("failures").EnumerateArray());

        Assert.Null(outcome.FinalResponse.TaskSolved);
        Assert.Equal("compile_error", outcome.FinalResponse.SandboxOutput!.Value.GetProperty("errorClassification").GetString());
    }

    [Fact]
    public async Task E2_CleanAllTestsPass_PassesPassingTestResultsAndRetainsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E2", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.NoError, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.False(outcome.LlmTask.SandboxFailed);
        Assert.Contains("set taskSolved to true or false", outcome.LlmTask.SystemPrompt);

        Assert.True(outcome.PromptProjection.GetProperty("compilation").GetProperty("success").GetBoolean());
        AssertLintAbsent(outcome.PromptProjection);

        var tests = outcome.PromptProjection.GetProperty("tests");
        Assert.Equal(2, tests.GetProperty("total").GetInt32());
        Assert.Equal(2, tests.GetProperty("passed").GetInt32());
        Assert.Equal(0, tests.GetProperty("failed").GetInt32());
        Assert.Empty(tests.GetProperty("failures").EnumerateArray());

        Assert.True(outcome.FinalResponse.TaskSolved);
        Assert.Equal("success", outcome.FinalResponse.SandboxOutput!.Value.GetProperty("errorClassification").GetString());
    }

    [Fact]
    public async Task E3_LintWarningsAllTestsPass_PassesWarningsAndPassingTestsAndRetainsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E3", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.NoError, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.False(outcome.LlmTask.SandboxFailed);
        Assert.Contains("set taskSolved to true or false", outcome.LlmTask.SystemPrompt);

        Assert.True(outcome.PromptProjection.GetProperty("compilation").GetProperty("success").GetBoolean());
        AssertLintWarningPresent(outcome.PromptProjection);

        var tests = outcome.PromptProjection.GetProperty("tests");
        Assert.Equal(2, tests.GetProperty("total").GetInt32());
        Assert.Equal(2, tests.GetProperty("passed").GetInt32());
        Assert.Equal(0, tests.GetProperty("failed").GetInt32());
        Assert.Empty(tests.GetProperty("failures").EnumerateArray());

        Assert.True(outcome.FinalResponse.TaskSolved);
    }

    [Fact]
    public async Task E4_CleanOutputMismatch_PassesExpectedAndActualOutputAndClearsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E4", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.WrongOutput, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.True(outcome.LlmTask.SandboxFailed);
        Assert.Contains("Set taskSolved to null.", outcome.LlmTask.SystemPrompt);

        AssertLintAbsent(outcome.PromptProjection);

        var tests = outcome.PromptProjection.GetProperty("tests");
        Assert.Equal(2, tests.GetProperty("total").GetInt32());
        Assert.Equal(1, tests.GetProperty("passed").GetInt32());
        Assert.Equal(1, tests.GetProperty("failed").GetInt32());

        var failure = Assert.Single(tests.GetProperty("failures").EnumerateArray());
        Assert.Equal(1, failure.GetProperty("index").GetInt32());
        Assert.Equal("5\n", failure.GetProperty("expectedStdout").GetString());
        Assert.Equal("13\n", failure.GetProperty("stdout").GetString());
        Assert.Equal(0, failure.GetProperty("exitCode").GetInt32());

        Assert.Null(outcome.FinalResponse.TaskSolved);
    }

    [Fact]
    public async Task E5_LintWarningsOutputMismatch_PassesWarningsPlusExpectedAndActualOutputAndClearsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E5", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.WrongOutput, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.True(outcome.LlmTask.SandboxFailed);

        AssertLintWarningPresent(outcome.PromptProjection);

        var failure = Assert.Single(outcome.PromptProjection.GetProperty("tests").GetProperty("failures").EnumerateArray());
        Assert.Equal(1, failure.GetProperty("index").GetInt32());
        Assert.Equal("5\n", failure.GetProperty("expectedStdout").GetString());
        Assert.Equal("13\n", failure.GetProperty("stdout").GetString());
        Assert.Equal(0, failure.GetProperty("exitCode").GetInt32());

        Assert.Null(outcome.FinalResponse.TaskSolved);
    }

    [Fact]
    public async Task E6_CleanAbnormalTermination_PassesExitStatusAndFailingOutputAndClearsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E6", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.RuntimeCrash, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.True(outcome.LlmTask.SandboxFailed);

        AssertLintAbsent(outcome.PromptProjection);

        var failure = Assert.Single(outcome.PromptProjection.GetProperty("tests").GetProperty("failures").EnumerateArray());
        Assert.Equal(1, failure.GetProperty("index").GetInt32());
        Assert.Equal(139, failure.GetProperty("exitCode").GetInt32());
        Assert.Equal("partial\n", failure.GetProperty("stdout").GetString());
        Assert.Contains("SEGV", failure.GetProperty("stderr").GetString());

        Assert.Null(outcome.FinalResponse.TaskSolved);
    }

    [Fact]
    public async Task E7_LintWarningsAbnormalTermination_PassesWarningsExitStatusAndFailingOutputAndClearsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E7", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.RuntimeCrash, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.True(outcome.LlmTask.SandboxFailed);

        AssertLintWarningPresent(outcome.PromptProjection);

        var failure = Assert.Single(outcome.PromptProjection.GetProperty("tests").GetProperty("failures").EnumerateArray());
        Assert.Equal(1, failure.GetProperty("index").GetInt32());
        Assert.Equal(139, failure.GetProperty("exitCode").GetInt32());
        Assert.Equal("partial\n", failure.GetProperty("stdout").GetString());
        Assert.Contains("SEGV", failure.GetProperty("stderr").GetString());

        Assert.Null(outcome.FinalResponse.TaskSolved);
    }

    [Fact]
    public async Task E8_CleanTimeout_PassesTimedOutTestsAndClearsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E8", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.RuntimeTimeout, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.True(outcome.LlmTask.SandboxFailed);

        AssertLintAbsent(outcome.PromptProjection);
        Assert.Equal("run_timeout", outcome.PromptProjection.GetProperty("errorClassification").GetString());

        var failure = Assert.Single(outcome.PromptProjection.GetProperty("tests").GetProperty("failures").EnumerateArray());
        Assert.Equal(1, failure.GetProperty("index").GetInt32());
        Assert.Equal(124, failure.GetProperty("exitCode").GetInt32());
        Assert.True(failure.GetProperty("timedOut").GetBoolean());
        Assert.Equal(2000, failure.GetProperty("durationMilliseconds").GetInt64());

        Assert.Null(outcome.FinalResponse.TaskSolved);
        Assert.Equal("run_timeout", outcome.FinalResponse.SandboxOutput!.Value.GetProperty("errorClassification").GetString());
    }

    [Fact]
    public async Task E9_LintWarningsTimeout_PassesWarningsAndTimedOutTestsAndClearsTaskSolvedJudgment()
    {
        var outcome = await ExercisePipelineForOutcomeAsync("E9", "submit", modelTaskSolved: true);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.RuntimeTimeout, outcome.RoutingTask.Sandbox.ErrorClassification);
        Assert.True(outcome.LlmTask.SandboxFailed);

        AssertLintWarningPresent(outcome.PromptProjection);
        Assert.Equal("run_timeout", outcome.PromptProjection.GetProperty("errorClassification").GetString());

        var failure = Assert.Single(outcome.PromptProjection.GetProperty("tests").GetProperty("failures").EnumerateArray());
        Assert.Equal(1, failure.GetProperty("index").GetInt32());
        Assert.Equal(124, failure.GetProperty("exitCode").GetInt32());
        Assert.True(failure.GetProperty("timedOut").GetBoolean());
        Assert.Equal(2000, failure.GetProperty("durationMilliseconds").GetInt64());

        Assert.Null(outcome.FinalResponse.TaskSolved);
    }

    [Theory]
    [InlineData("E2", false)]
    [InlineData("E2", null)]
    [InlineData("E3", false)]
    [InlineData("E3", null)]
    public async Task E2AndE3_SubmitAction_RetainsFalseAndNullModelJudgments(string equivalenceClass, bool? modelJudgment)
    {
        var outcome = await ExercisePipelineForOutcomeAsync(equivalenceClass, "submit", modelTaskSolved: modelJudgment);

        Assert.False(outcome.LlmTask.SandboxFailed);
        Assert.Equal(modelJudgment, outcome.FinalResponse.TaskSolved);
    }

    [Theory]
    [InlineData("E6")]
    [InlineData("E7")]
    public async Task E6AndE7_NonZeroNonSignalExit_ClassifiesAsRuntimeErrorAndClearsTaskSolvedJudgment(string equivalenceClass)
    {
        var outcome = await ExercisePipelineForOutcomeAsync(
            equivalenceClass,
            "submit",
            modelTaskSolved: true,
            abnormalExitCode: 1);

        Assert.Equal(SandboxErrorClassifier.ErrorTypes.RuntimeError, outcome.RoutingTask.Sandbox.ErrorClassification);
        var failure = Assert.Single(outcome.PromptProjection.GetProperty("tests").GetProperty("failures").EnumerateArray());
        Assert.Equal(1, failure.GetProperty("exitCode").GetInt32());
        Assert.Null(outcome.FinalResponse.TaskSolved);
    }

    [Theory]
    [InlineData("E1")]
    [InlineData("E2")]
    [InlineData("E3")]
    [InlineData("E4")]
    [InlineData("E5")]
    [InlineData("E6")]
    [InlineData("E7")]
    [InlineData("E8")]
    [InlineData("E9")]
    public async Task E1ToE9_HintAction_ProceedsToModelWithHintModeAndClearsTaskSolvedJudgment(string equivalenceClass)
    {
        var outcome = await ExercisePipelineForOutcomeAsync(equivalenceClass, "hint", modelTaskSolved: true);

        Assert.Equal("hint", outcome.LlmTask.EvaluationMode);
        Assert.Contains("The student requested a hint.", outcome.LlmTask.SystemPrompt);
        Assert.Contains("Set taskSolved to null.", outcome.LlmTask.SystemPrompt);
        Assert.Equal(SubmissionStatus.COMPLETED, outcome.FinalResponse.Status);
        Assert.False(string.IsNullOrWhiteSpace(outcome.FinalResponse.LlmFeedback));
        Assert.Null(outcome.FinalResponse.TaskSolved);
    }

    [Theory]
    [InlineData("E1")]
    [InlineData("E2")]
    [InlineData("E3")]
    [InlineData("E4")]
    [InlineData("E5")]
    [InlineData("E6")]
    [InlineData("E7")]
    [InlineData("E8")]
    [InlineData("E9")]
    public async Task E1ToE9_RunAction_CompletesWithoutInvokingRouterOrModel(string equivalenceClass)
    {
        var student = await _fixture.SeedUserAsync($"run_{equivalenceClass}_{Guid.NewGuid():N}"[..24], "Password123!", UserRole.Student);
        var assignment = await _fixture.SeedAssignmentAsync($"Run Matrix ({equivalenceClass})", testCases: ConfiguredTestCases);
        var token = _fixture.GenerateJwt(student);

        using var runReq = new HttpRequestMessage(HttpMethod.Post, "/api/submissions/run");
        runReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        runReq.Content = JsonContent.Create(new CodeActionRequest(
            assignment.Id,
            "int main(void) { return 0; }",
            "routing",
            "2 3\n"));

        var runResp = await _client.SendAsync(runReq);
        Assert.Equal(HttpStatusCode.Accepted, runResp.StatusCode);
        var accepted = await runResp.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);

        var sandboxTask = Assert.Single(_fixture.TaskPublisher.PublishedSandboxTasks, t => t.SubmissionId == accepted.SubmissionId);
        var sandboxResult = BuildOutcomeSandboxResult(equivalenceClass, accepted.SubmissionId);

        var sandboxConsumer = new SandboxResultConsumer(
            NullLogger<SandboxResultConsumer>.Instance,
            null!,
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.TaskPublisher,
            _fixture.SubmissionEvents);

        await sandboxConsumer.ProcessResultAsync(sandboxResult, sandboxTask.TraceParent, CancellationToken.None);
        await sandboxConsumer.ProcessResultAsync(sandboxResult, sandboxTask.TraceParent, CancellationToken.None);

        Assert.DoesNotContain(_fixture.TaskPublisher.PublishedRoutingTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.DoesNotContain(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);

        var terminalNotifications = _fixture.SubmissionEvents.PublishedNotifications
            .Where(n => n.SubmissionId == accepted.SubmissionId && n.EventType is "completed" or "failed")
            .ToList();
        Assert.Single(terminalNotifications);

        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"/api/submissions/{accepted.SubmissionId}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var getResp = await _client.SendAsync(getReq);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        var finalResponse = await getResp.Content.ReadFromJsonAsync<SubmissionResponse>(JsonOptions);
        Assert.NotNull(finalResponse);
        Assert.Equal(SubmissionStatus.COMPLETED, finalResponse.Status);
        Assert.Null(finalResponse.LlmFeedback);
        Assert.Null(finalResponse.TaskSolved);
        Assert.NotNull(finalResponse.SandboxOutput);
    }

    [Theory]
    [InlineData("E2", true)]
    [InlineData("E4", null)]
    public async Task ExplicitBackendPath_SkipsRouterIgnoresDuplicateSandboxResultsAndPreservesJudgmentRules(
        string equivalenceClass,
        bool? expectedTaskSolved)
    {
        var student = await _fixture.SeedUserAsync($"direct_{equivalenceClass}_{Guid.NewGuid():N}"[..24], "Password123!", UserRole.Student);
        var assignment = await _fixture.SeedAssignmentAsync($"Direct Matrix ({equivalenceClass})", testCases: ConfiguredTestCases);
        var token = _fixture.GenerateJwt(student);

        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/submissions");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "int main(void) { return 0; }",
            "local",
            "submit"));

        var resp = await _client.SendAsync(req);
        Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
        var accepted = await resp.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);

        var sandboxResult = BuildOutcomeSandboxResult(equivalenceClass, accepted.SubmissionId);
        var sandboxConsumer = new SandboxResultConsumer(
            NullLogger<SandboxResultConsumer>.Instance,
            null!,
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.TaskPublisher,
            _fixture.SubmissionEvents);

        await sandboxConsumer.ProcessResultAsync(sandboxResult, null, CancellationToken.None);
        await sandboxConsumer.ProcessResultAsync(sandboxResult, null, CancellationToken.None);

        Assert.DoesNotContain(_fixture.TaskPublisher.PublishedRoutingTasks, t => t.SubmissionId == accepted.SubmissionId);
        var llmTask = Assert.Single(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);

        var processorConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["LocalLlm:ModelName"] = "test-tutor-model" })
            .Build();
        var processor = new LlmTaskProcessor(processorConfig, new StubCompletionHttpClientFactory("Direct feedback.", true));
        var completion = await processor.CompleteAsync(llmTask, CancellationToken.None);

        var llmConsumer = new LlmResultConsumer(
            NullLogger<LlmResultConsumer>.Instance,
            null!,
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.SubmissionEvents);

        await llmConsumer.ProcessResultAsync(
            new LlmResult(accepted.SubmissionId, "success", completion.FeedbackMarkdown, completion.TokenUsage, null, completion.TaskSolved),
            null,
            CancellationToken.None);

        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"/api/submissions/{accepted.SubmissionId}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var getResp = await _client.SendAsync(getReq);
        var finalResponse = await getResp.Content.ReadFromJsonAsync<SubmissionResponse>(JsonOptions);
        Assert.NotNull(finalResponse);
        Assert.Equal(SubmissionStatus.COMPLETED, finalResponse.Status);
        Assert.Equal(expectedTaskSolved, finalResponse.TaskSolved);
    }
}
