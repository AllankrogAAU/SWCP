using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using coreApi.Data;
using coreApi.Endpoints;
using coreApi.Models;
using coreApi.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SWCP.Contracts;

namespace SWCP.Tests.Component;

public sealed class SubmissionBoundaryAndActionTests : IClassFixture<CoreApiTestFixture>
{
    private const int MaxSourceBytes = 1_000_000;
    private const int MaxStdinBytes = 65_536;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HttpClient _client;
    private readonly CoreApiTestFixture _fixture;

    public SubmissionBoundaryAndActionTests(CoreApiTestFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.CreateClient();
    }

    private sealed record StateSnapshot(int Submissions, int SandboxTasks, int RoutingTasks, int LlmTasks);

    private async Task<StateSnapshot> CaptureStateAsync()
    {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        return new StateSnapshot(
            await db.Submissions.CountAsync(),
            _fixture.TaskPublisher.PublishedSandboxTasks.Count,
            _fixture.TaskPublisher.PublishedRoutingTasks.Count,
            _fixture.TaskPublisher.PublishedLlmTasks.Count);
    }

    private async Task AssertStateUnchangedAsync(StateSnapshot before)
    {
        using var scope = _fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        Assert.Equal(before.Submissions, await db.Submissions.CountAsync());
        Assert.Equal(before.SandboxTasks, _fixture.TaskPublisher.PublishedSandboxTasks.Count);
        Assert.Equal(before.RoutingTasks, _fixture.TaskPublisher.PublishedRoutingTasks.Count);
        Assert.Equal(before.LlmTasks, _fixture.TaskPublisher.PublishedLlmTasks.Count);
    }

    private Task<User> SeedFreshStudentAsync() =>
        _fixture.SeedUserAsync($"student_{Guid.NewGuid():N}"[..20], "Password123!", UserRole.Student);

    private Task<User> SeedFreshTeacherAsync() =>
        _fixture.SeedUserAsync($"teacher_{Guid.NewGuid():N}"[..20], "Password123!", UserRole.Teacher);

    private async Task<HttpResponseMessage> PostRawJsonAsync(string route, string rawJson, string? bearerToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json")
        };
        if (bearerToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return await _client.SendAsync(request);
    }

    [Theory]
    [InlineData("/api/submissions", false)]
    [InlineData("/api/submissions", true)]
    [InlineData("/api/submissions/run", true)]
    [InlineData("/api/submissions/hint", true)]
    public async Task SubmissionRoutes_SourceAtExact1MbUtf8Limit_Returns202AndPublishesTask(string route, bool useMultibyteUtf8)
    {
        var student = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Exact 1MB Boundary");
        var token = _fixture.GenerateJwt(student);

        var source = useMultibyteUtf8
            ? new string('é', MaxSourceBytes / 2)
            : new string('a', MaxSourceBytes);

        Assert.Equal(MaxSourceBytes, Encoding.UTF8.GetByteCount(source));
        if (useMultibyteUtf8)
        {
            Assert.Equal(MaxSourceBytes / 2, source.Length);
        }

        var before = await CaptureStateAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new CreateSubmissionRequest(assignment.Id, source, "local", "submit"));

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var accepted = await response.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);
        Assert.Equal(SubmissionStatus.SANDBOX_QUEUED, accepted.Status);
        Assert.Equal(before.SandboxTasks + 1, _fixture.TaskPublisher.PublishedSandboxTasks.Count);

        var publishedTask = Assert.Single(_fixture.TaskPublisher.PublishedSandboxTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.Equal(MaxSourceBytes, Encoding.UTF8.GetByteCount(publishedTask.Source));
    }

    [Theory]
    [InlineData("/api/submissions", "empty")]
    [InlineData("/api/submissions/run", "empty")]
    [InlineData("/api/submissions/hint", "empty")]
    [InlineData("/api/submissions", "ascii_over_limit")]
    [InlineData("/api/submissions/run", "ascii_over_limit")]
    [InlineData("/api/submissions/hint", "ascii_over_limit")]
    [InlineData("/api/submissions", "multibyte_over_limit")]
    [InlineData("/api/submissions/run", "multibyte_over_limit")]
    [InlineData("/api/submissions/hint", "multibyte_over_limit")]
    public async Task SubmissionRoutes_EmptyOrOver1MbUtf8Source_Returns400WithoutCreatingSubmissionOrTask(
        string route,
        string sourceKind)
    {
        var student = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Source Reject Boundary");
        var token = _fixture.GenerateJwt(student);

        var source = sourceKind switch
        {
            "empty" => string.Empty,
            "ascii_over_limit" => new string('a', MaxSourceBytes + 1),
            "multibyte_over_limit" => new string('é', (MaxSourceBytes / 2) - 1) + '€',
            _ => throw new ArgumentOutOfRangeException(nameof(sourceKind))
        };

        if (sourceKind != "empty")
        {
            Assert.Equal(MaxSourceBytes + 1, Encoding.UTF8.GetByteCount(source));
        }

        if (sourceKind == "multibyte_over_limit")
        {
            Assert.True(source.Length < MaxSourceBytes);
        }

        var before = await CaptureStateAsync();

        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new CreateSubmissionRequest(assignment.Id, source, "local", "submit"));

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertStateUnchangedAsync(before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunSubmission_StdinAtExact64KbUtf8Limit_Returns202AndPassesStdinToSandbox(bool useMultibyteUtf8)
    {
        var student = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Exact 64KB Stdin Boundary");
        var token = _fixture.GenerateJwt(student);

        var stdin = useMultibyteUtf8
            ? new string('é', MaxStdinBytes / 2)
            : new string('x', MaxStdinBytes);

        Assert.Equal(MaxStdinBytes, Encoding.UTF8.GetByteCount(stdin));
        if (useMultibyteUtf8)
        {
            Assert.Equal(MaxStdinBytes / 2, stdin.Length);
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/submissions/run");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new CodeActionRequest(
            assignment.Id,
            "int main(void) { return 0; }",
            "routing",
            stdin));

        var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var accepted = await response.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);

        var publishedTask = Assert.Single(_fixture.TaskPublisher.PublishedSandboxTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.Equal(MaxStdinBytes, Encoding.UTF8.GetByteCount(publishedTask.RunStdin));
    }

    [Theory]
    [InlineData("/api/submissions", "null")]
    [InlineData("/api/submissions/run", "null")]
    [InlineData("/api/submissions/hint", "null")]
    [InlineData("/api/submissions", "ascii_over_limit")]
    [InlineData("/api/submissions/run", "ascii_over_limit")]
    [InlineData("/api/submissions/hint", "ascii_over_limit")]
    [InlineData("/api/submissions", "multibyte_over_limit")]
    [InlineData("/api/submissions/run", "multibyte_over_limit")]
    [InlineData("/api/submissions/hint", "multibyte_over_limit")]
    public async Task SubmissionRoutes_NullOrOver64KbUtf8Stdin_Returns400WithoutCreatingSubmissionOrTask(
        string route,
        string stdinKind)
    {
        var student = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Stdin Reject Boundary");
        var token = _fixture.GenerateJwt(student);

        string? stdin = stdinKind switch
        {
            "null" => null,
            "ascii_over_limit" => new string('x', MaxStdinBytes + 1),
            "multibyte_over_limit" => new string('é', (MaxStdinBytes / 2) - 1) + '€',
            _ => throw new ArgumentOutOfRangeException(nameof(stdinKind))
        };

        if (stdin is not null)
        {
            Assert.Equal(MaxStdinBytes + 1, Encoding.UTF8.GetByteCount(stdin));
        }

        if (stdinKind == "multibyte_over_limit")
        {
            Assert.True(stdin!.Length < MaxStdinBytes);
        }

        var payload = JsonSerializer.Serialize(new
        {
            assignmentId = assignment.Id,
            sourceCode = "int main(void) { return 0; }",
            llmBackend = "routing",
            action = "submit",
            standardInput = stdin
        });

        var before = await CaptureStateAsync();
        var response = await PostRawJsonAsync(route, payload, token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertStateUnchangedAsync(before);
    }

    [Theory]
    [InlineData("/api/submissions", "{ \"assignmentId\": ")]
    [InlineData("/api/submissions/run", "{ \"assignmentId\": ")]
    [InlineData("/api/submissions/hint", "{ \"assignmentId\": ")]
    [InlineData("/api/submissions", "")]
    [InlineData("/api/submissions", "null")]
    [InlineData("/api/submissions", "{}")]
    [InlineData("/api/submissions", "{\"sourceCode\":\"int main(void){return 0;}\"}")]
    [InlineData("/api/submissions", "{\"assignmentId\":\"00000000-0000-0000-0000-000000000000\",\"sourceCode\":\"int main(void){return 0;}\"}")]
    [InlineData("/api/submissions", "{\"assignmentId\":\"not-a-uuid\",\"sourceCode\":\"int main(void){return 0;}\"}")]
    [InlineData("/api/submissions", "{\"assignmentId\":\"__ASSIGNMENT_ID__\"}")]
    [InlineData("/api/submissions", "{\"assignmentId\":\"__ASSIGNMENT_ID__\",\"sourceCode\":null}")]
    [InlineData("/api/submissions", "{\"assignmentId\":\"__ASSIGNMENT_ID__\",\"sourceCode\":123}")]
    [InlineData("/api/submissions", "{\"assignmentId\":\"__ASSIGNMENT_ID__\",\"sourceCode\":\"int main(void){return 0;}\",\"llmBackend\":null}")]
    [InlineData("/api/submissions", "{\"assignmentId\":\"__ASSIGNMENT_ID__\",\"sourceCode\":\"int main(void){return 0;}\",\"action\":null}")]
    [InlineData("/api/submissions/run", "{\"assignmentId\":\"__ASSIGNMENT_ID__\"}")]
    [InlineData("/api/submissions/hint", "{\"assignmentId\":\"__ASSIGNMENT_ID__\",\"sourceCode\":null}")]
    public async Task SubmissionRoutes_MalformedJsonOrMissingInvalidFields_Returns400WithoutCreatingSubmissionOrTask(
        string route,
        string rawPayloadTemplate)
    {
        var student = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Malformed Request Assignment");
        var token = _fixture.GenerateJwt(student);

        var rawPayload = rawPayloadTemplate.Replace("__ASSIGNMENT_ID__", assignment.Id.ToString("D"));
        var before = await CaptureStateAsync();

        var response = await PostRawJsonAsync(route, rawPayload, token);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertStateUnchangedAsync(before);
    }

    [Theory]
    [InlineData("/api/submissions", "routing", "compile")]
    [InlineData("/api/submissions", "routing", "grade")]
    [InlineData("/api/submissions", "routing", "")]
    [InlineData("/api/submissions", "openai", "submit")]
    [InlineData("/api/submissions", "", "submit")]
    [InlineData("/api/submissions/run", "unsupported", "run")]
    [InlineData("/api/submissions/hint", "unsupported", "hint")]
    public async Task SubmissionRoutes_UnsupportedActionOrBackend_Returns400WithoutCreatingSubmissionOrTask(
        string route,
        string llmBackend,
        string action)
    {
        var student = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Unsupported Enum Assignment");
        var token = _fixture.GenerateJwt(student);

        var before = await CaptureStateAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "int main(void) { return 0; }",
            llmBackend,
            action));

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertStateUnchangedAsync(before);
    }

    [Theory]
    [InlineData("/api/submissions")]
    [InlineData("/api/submissions/run")]
    [InlineData("/api/submissions/hint")]
    public async Task SubmissionRoutes_NonExistentAssignment_Returns404WithoutCreatingSubmissionOrTask(string route)
    {
        var student = await SeedFreshStudentAsync();
        var token = _fixture.GenerateJwt(student);

        var before = await CaptureStateAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Content = JsonContent.Create(new CreateSubmissionRequest(
            Guid.NewGuid(),
            "int main(void) { return 0; }",
            "routing",
            "submit"));

        var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await AssertStateUnchangedAsync(before);
    }

    [Theory]
    [InlineData("/api/submissions", "none")]
    [InlineData("/api/submissions/run", "none")]
    [InlineData("/api/submissions/hint", "none")]
    [InlineData("/api/submissions", "malformed")]
    [InlineData("/api/submissions/run", "tampered")]
    [InlineData("/api/submissions/hint", "deleted_user")]
    public async Task SubmissionRoutes_MissingOrInvalidBearerToken_Returns401WithoutCreatingSubmissionOrTask(
        string route,
        string tokenCase)
    {
        var assignment = await _fixture.SeedAssignmentAsync("Auth Boundary Assignment");
        var validStudent = await SeedFreshStudentAsync();
        var validToken = _fixture.GenerateJwt(validStudent);

        string? token = tokenCase switch
        {
            "none" => null,
            "malformed" => "not-a-valid-jwt",
            "tampered" => validToken[..^5] + "XXXXX",
            "deleted_user" => _fixture.GenerateJwt(new User
            {
                Id = Guid.NewGuid(),
                Username = "unpersisted_user",
                Role = UserRole.Student,
                CreatedAtUtc = DateTimeOffset.UtcNow
            }),
            _ => throw new ArgumentOutOfRangeException(nameof(tokenCase))
        };

        var before = await CaptureStateAsync();
        var payload = JsonSerializer.Serialize(new CreateSubmissionRequest(
            assignment.Id,
            "int main(void) { return 0; }",
            "routing",
            "submit"));

        var response = await PostRawJsonAsync(route, payload, token);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await AssertStateUnchangedAsync(before);
    }

    [Theory]
    [InlineData("/api/submissions")]
    [InlineData("/api/submissions/run")]
    [InlineData("/api/submissions/hint")]
    public async Task SubmissionRoutes_WhenSubmissionAlreadyActive_Returns409ConflictWithoutCreatingSubmissionOrTask(
        string secondRoute)
    {
        var student = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Active Conflict Assignment");
        var token = _fixture.GenerateJwt(student);

        using var firstReq = new HttpRequestMessage(HttpMethod.Post, "/api/submissions");
        firstReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        firstReq.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "int main(void) { return 0; }",
            "routing",
            "submit"));

        var firstResp = await _client.SendAsync(firstReq);
        Assert.Equal(HttpStatusCode.Accepted, firstResp.StatusCode);
        var firstAccepted = await firstResp.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(firstAccepted);

        var beforeSecond = await CaptureStateAsync();

        using var secondReq = new HttpRequestMessage(HttpMethod.Post, secondRoute);
        secondReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        secondReq.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "int main(void) { return 1; }",
            "routing",
            "submit"));

        var secondResp = await _client.SendAsync(secondReq);
        Assert.Equal(HttpStatusCode.Conflict, secondResp.StatusCode);

        var conflictJson = await secondResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(firstAccepted.SubmissionId, conflictJson.GetProperty("activeSubmissionId").GetGuid());
        Assert.Equal("SANDBOX_QUEUED", conflictJson.GetProperty("status").GetString());

        await AssertStateUnchangedAsync(beforeSecond);
    }

    [Theory]
    [InlineData("/api/submissions/run")]
    [InlineData("/api/submissions")]
    public async Task RunAction_PassesStdinSkipsSavedTestCasesAndCompletesWithoutPublishingRoutingOrLlmWork(string route)
    {
        var student = await SeedFreshStudentAsync();
        var savedTests = new[]
        {
            new SandboxTestCase("2 3\n", "5\n", 2000, 64),
            new SandboxTestCase("10 20\n", "30\n", 2000, 64)
        };
        const string harness = "int add(int a, int b); int main(void) { return add(1, 2); }";
        var assignment = await _fixture.SeedAssignmentAsync("Run Action Contract", "arithmetic", savedTests, harness);
        var token = _fixture.GenerateJwt(student);

        using var runReq = new HttpRequestMessage(HttpMethod.Post, route);
        runReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        runReq.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "int add(int a, int b) { return a + b; }",
            "routing",
            "run",
            "7 8\n"));

        var runResp = await _client.SendAsync(runReq);
        Assert.Equal(HttpStatusCode.Accepted, runResp.StatusCode);
        var accepted = await runResp.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);
        Assert.Equal(SubmissionStatus.SANDBOX_QUEUED, accepted.Status);

        var sandboxTask = Assert.Single(_fixture.TaskPublisher.PublishedSandboxTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.Equal("7 8\n", sandboxTask.RunStdin);
        Assert.Empty(sandboxTask.TestCases);
        Assert.Equal(harness, sandboxTask.HarnessSource);
        Assert.DoesNotContain(_fixture.TaskPublisher.PublishedRoutingTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.DoesNotContain(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);

        var sandboxConsumer = new SandboxResultConsumer(
            NullLogger<SandboxResultConsumer>.Instance,
            null!,
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.TaskPublisher,
            _fixture.SubmissionEvents);

        await sandboxConsumer.ProcessResultAsync(
            new SandboxResult(
                accepted.SubmissionId,
                new CompilationResult(true, "", "", 0, 12),
                [],
                [new SandboxTestResult(true, "15\n", "", 0, 4, null)],
                "success"),
            sandboxTask.TraceParent,
            CancellationToken.None);

        Assert.DoesNotContain(_fixture.TaskPublisher.PublishedRoutingTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.DoesNotContain(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);

        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"/api/submissions/{accepted.SubmissionId}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var getResp = await _client.SendAsync(getReq);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        var result = await getResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("run", result.GetProperty("action").GetString());
        Assert.Equal("COMPLETED", result.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("llmFeedback").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("taskSolved").ValueKind);
        Assert.Equal("15\n", result.GetProperty("sandboxOutput").GetProperty("testResults")[0].GetProperty("stdout").GetString());
    }

    [Theory]
    [InlineData("/api/submissions/hint", "hint", "routing")]
    [InlineData("/api/submissions/hint", "hint", "local")]
    [InlineData("/api/submissions", "submit", "routing")]
    [InlineData("/api/submissions", "submit", "azure")]
    public async Task HintAndSubmitActions_PersistExpectedActionIncludeTestCasesAndEnterIntendedPipeline(
        string route,
        string expectedAction,
        string requestedBackend)
    {
        var student = await SeedFreshStudentAsync();
        var savedTests = new[]
        {
            new SandboxTestCase("4 5\n", "9\n", 2000, 64)
        };
        var assignment = await _fixture.SeedAssignmentAsync("Pipeline Action Contract", "addition", savedTests);
        var token = _fixture.GenerateJwt(student);

        using var createReq = new HttpRequestMessage(HttpMethod.Post, route);
        createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        createReq.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "#include <stdio.h>\nint main(void) { printf(\"9\\n\"); return 0; }",
            requestedBackend,
            expectedAction,
            "ignored-for-non-run\n"));

        var createResp = await _client.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.Accepted, createResp.StatusCode);
        var accepted = await createResp.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);

        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var persisted = await db.Submissions.AsNoTracking().SingleAsync(s => s.Id == accepted.SubmissionId);
            Assert.Equal(expectedAction, persisted.Action);
            Assert.Equal(requestedBackend, persisted.LlmBackend);
            Assert.Equal(SubmissionStatus.SANDBOX_QUEUED, persisted.Status);
        }

        var sandboxTask = Assert.Single(_fixture.TaskPublisher.PublishedSandboxTasks, t => t.SubmissionId == accepted.SubmissionId);
        Assert.Equal(string.Empty, sandboxTask.RunStdin);
        var forwardedTest = Assert.Single(sandboxTask.TestCases);
        Assert.Equal("4 5\n", forwardedTest.Stdin);
        Assert.Equal("9\n", forwardedTest.ExpectedStdout);

        var sandboxConsumer = new SandboxResultConsumer(
            NullLogger<SandboxResultConsumer>.Instance,
            null!,
            _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            _fixture.TaskPublisher,
            _fixture.SubmissionEvents);

        await sandboxConsumer.ProcessResultAsync(
            new SandboxResult(
                accepted.SubmissionId,
                new CompilationResult(true, "", "", 0, 15),
                [],
                [new SandboxTestResult(true, "9\n", "", 0, 5, 1.1)],
                "success"),
            sandboxTask.TraceParent,
            CancellationToken.None);

        if (requestedBackend == "routing")
        {
            var routingTask = Assert.Single(_fixture.TaskPublisher.PublishedRoutingTasks, t => t.SubmissionId == accepted.SubmissionId);
            Assert.Equal(SandboxErrorClassifier.ErrorTypes.NoError, routingTask.Sandbox.ErrorClassification);
            Assert.DoesNotContain(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);

            var routingConsumer = new RoutingResultConsumer(
                NullLogger<RoutingResultConsumer>.Instance,
                null!,
                _fixture.Services.GetRequiredService<IServiceScopeFactory>(),
                _fixture.TaskPublisher,
                _fixture.SubmissionEvents);

            await routingConsumer.ProcessResultAsync(
                new RoutingResult(accepted.SubmissionId, "local"),
                sandboxTask.TraceParent,
                CancellationToken.None);

            var routedLlmTask = Assert.Single(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);
            Assert.Equal("local", routedLlmTask.Backend);
            Assert.Equal(expectedAction, routedLlmTask.EvaluationMode);
        }
        else
        {
            Assert.DoesNotContain(_fixture.TaskPublisher.PublishedRoutingTasks, t => t.SubmissionId == accepted.SubmissionId);
            var directLlmTask = Assert.Single(_fixture.TaskPublisher.PublishedLlmTasks, t => t.SubmissionId == accepted.SubmissionId);
            Assert.Equal(requestedBackend, directLlmTask.Backend);
            Assert.Equal(expectedAction, directLlmTask.EvaluationMode);
        }
    }

    [Fact]
    public async Task GetEvents_OtherStudentsSubmission_Returns403Forbidden()
    {
        var owner = await SeedFreshStudentAsync();
        var otherStudent = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Cross-Student Events Assignment");

        var ownerToken = _fixture.GenerateJwt(owner);
        using var submitReq = new HttpRequestMessage(HttpMethod.Post, "/api/submissions");
        submitReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ownerToken);
        submitReq.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "int main(void) { return 0; }",
            "local",
            "submit"));

        var submitResp = await _client.SendAsync(submitReq);
        Assert.Equal(HttpStatusCode.Accepted, submitResp.StatusCode);
        var accepted = await submitResp.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);

        var otherToken = _fixture.GenerateJwt(otherStudent);
        using var eventsReq = new HttpRequestMessage(HttpMethod.Get, $"/api/submissions/{accepted.SubmissionId}/events");
        eventsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", otherToken);

        var eventsResp = await _client.SendAsync(eventsReq, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Forbidden, eventsResp.StatusCode);
    }

    [Fact]
    public async Task TeacherRole_CanReadStreamEventsAndCancelStudentSubmission()
    {
        var student = await SeedFreshStudentAsync();
        var teacher = await SeedFreshTeacherAsync();
        var assignment = await _fixture.SeedAssignmentAsync("Teacher Inspection Assignment");

        var studentToken = _fixture.GenerateJwt(student);
        using var submitReq = new HttpRequestMessage(HttpMethod.Post, "/api/submissions");
        submitReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", studentToken);
        submitReq.Content = JsonContent.Create(new CreateSubmissionRequest(
            assignment.Id,
            "int main(void) { return 0; }",
            "local",
            "submit"));

        var submitResp = await _client.SendAsync(submitReq);
        Assert.Equal(HttpStatusCode.Accepted, submitResp.StatusCode);
        var accepted = await submitResp.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(accepted);

        var teacherToken = _fixture.GenerateJwt(teacher);

        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"/api/submissions/{accepted.SubmissionId}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);
        var getResp = await _client.SendAsync(getReq);
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);

        using var cancelReq = new HttpRequestMessage(HttpMethod.Post, $"/api/submissions/{accepted.SubmissionId}/cancel");
        cancelReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);
        var cancelResp = await _client.SendAsync(cancelReq);
        Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);

        using var eventsReq = new HttpRequestMessage(HttpMethod.Get, $"/api/submissions/{accepted.SubmissionId}/events");
        eventsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", teacherToken);
        var eventsResp = await _client.SendAsync(eventsReq, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, eventsResp.StatusCode);
        Assert.Equal("text/event-stream", eventsResp.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task ListSubmissions_EnforcesAuthenticationAndIsolatesEachStudentsHistory()
    {
        var unauthenticatedResp = await _client.GetAsync("/api/submissions");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedResp.StatusCode);

        var studentA = await SeedFreshStudentAsync();
        var studentB = await SeedFreshStudentAsync();
        var assignment = await _fixture.SeedAssignmentAsync("History Isolation Assignment");

        var tokenA = _fixture.GenerateJwt(studentA);
        using var reqA = new HttpRequestMessage(HttpMethod.Post, "/api/submissions");
        reqA.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
        reqA.Content = JsonContent.Create(new CreateSubmissionRequest(assignment.Id, "int main(void) { return 0; }", "local", "submit"));
        var respA = await _client.SendAsync(reqA);
        var acceptedA = await respA.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(acceptedA);

        var tokenB = _fixture.GenerateJwt(studentB);
        using var reqB = new HttpRequestMessage(HttpMethod.Post, "/api/submissions");
        reqB.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);
        reqB.Content = JsonContent.Create(new CreateSubmissionRequest(assignment.Id, "int main(void) { return 0; }", "local", "submit"));
        var respB = await _client.SendAsync(reqB);
        var acceptedB = await respB.Content.ReadFromJsonAsync<SubmissionAcceptedResponse>(JsonOptions);
        Assert.NotNull(acceptedB);

        using var listReqA = new HttpRequestMessage(HttpMethod.Get, "/api/submissions");
        listReqA.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
        var listRespA = await _client.SendAsync(listReqA);
        Assert.Equal(HttpStatusCode.OK, listRespA.StatusCode);

        var itemsA = await listRespA.Content.ReadFromJsonAsync<List<SubmissionListResponse>>(JsonOptions);
        Assert.NotNull(itemsA);
        Assert.Contains(itemsA, item => item.SubmissionId == acceptedA.SubmissionId);
        Assert.DoesNotContain(itemsA, item => item.SubmissionId == acceptedB.SubmissionId);
    }
}
