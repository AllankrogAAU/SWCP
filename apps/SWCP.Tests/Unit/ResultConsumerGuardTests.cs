using System.Text.Json;
using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SWCP.Contracts;
using SWCP.Tests.Component;

namespace SWCP.Tests.Unit;

/// <summary>
/// Idempotency guards (R-5) and the remaining decision branches of the three Core API result
/// consumers: a result that arrives after its submission has moved on, or for a submission that
/// does not exist, must change nothing and publish nothing.
/// </summary>
public sealed class ResultConsumerGuardTests
{
    private const string Source = "int main() { return 0; }";

    private static SandboxResult CreateSandboxResult(Guid submissionId, string? errorClassification = "wrong-answer") => new(
        submissionId,
        new CompilationResult(true, "", "", 0, 10),
        [],
        [new SandboxTestResult(false, "1", "2", 0, 5, 1.2)],
        errorClassification);

    private static async Task<Guid> SeedSubmissionAsync(
        CoreApiTestFixture fixture,
        SubmissionStatus status,
        string llmBackend = "routing",
        string? feedback = null,
        bool withSandboxOutput = true)
    {
        var user = await fixture.SeedUserAsync($"student-{Guid.NewGuid():N}", "Password123!", UserRole.Student);
        var assignment = await fixture.SeedAssignmentAsync("Pointers", "pointers");
        var submissionId = Guid.NewGuid();

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        db.Submissions.Add(new Submission
        {
            Id = submissionId,
            UserId = user.Id,
            AssignmentId = assignment.Id,
            SourceCode = Source,
            Action = "submit",
            LlmBackend = llmBackend,
            Status = status,
            LlmFeedback = feedback,
            SandboxOutputJson = withSandboxOutput ? JsonSerializer.Serialize(CreateSandboxResult(submissionId)) : null,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return submissionId;
    }

    private static async Task<Submission> LoadAsync(CoreApiTestFixture fixture, Guid submissionId)
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await db.Submissions.FindAsync(submissionId);
        Assert.NotNull(submission);
        return submission;
    }

    private static SandboxResultConsumer SandboxConsumer(CoreApiTestFixture fixture) => new(
        NullLogger<SandboxResultConsumer>.Instance,
        null!,
        fixture.Services.GetRequiredService<IServiceScopeFactory>(),
        fixture.TaskPublisher,
        fixture.Services.GetRequiredService<SubmissionEvents>());

    private static RoutingResultConsumer RoutingConsumer(CoreApiTestFixture fixture, string? forceTarget = null) => new(
        NullLogger<RoutingResultConsumer>.Instance,
        null!,
        fixture.Services.GetRequiredService<IServiceScopeFactory>(),
        fixture.TaskPublisher,
        fixture.Services.GetRequiredService<SubmissionEvents>(),
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Routing:ForceTarget"] = forceTarget })
            .Build());

    private static LlmResultConsumer LlmConsumer(CoreApiTestFixture fixture) => new(
        NullLogger<LlmResultConsumer>.Instance,
        null!,
        fixture.Services.GetRequiredService<IServiceScopeFactory>(),
        fixture.Services.GetRequiredService<SubmissionEvents>());

    private static void AssertNothingPublished(CoreApiTestFixture fixture)
    {
        Assert.Empty(fixture.TaskPublisher.PublishedSandboxTasks);
        Assert.Empty(fixture.TaskPublisher.PublishedRoutingTasks);
        Assert.Empty(fixture.TaskPublisher.PublishedLlmTasks);
        Assert.Empty(fixture.SubmissionEvents.PublishedNotifications);
    }

    [Theory]
    [InlineData(SubmissionStatus.COMPLETED)]
    [InlineData(SubmissionStatus.FAILED)]
    [InlineData(SubmissionStatus.ROUTING_QUEUED)]
    [InlineData(SubmissionStatus.LLM_QUEUED)]
    [InlineData(SubmissionStatus.LLM_PROCESSING)]
    public async Task SandboxResult_AfterSubmissionMovedOn_IsIgnoredWithoutSideEffects(SubmissionStatus status)
    {
        using var fixture = new CoreApiTestFixture();
        var submissionId = await SeedSubmissionAsync(fixture, status, withSandboxOutput: false);

        await SandboxConsumer(fixture).ProcessResultAsync(CreateSandboxResult(submissionId), null, CancellationToken.None);

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(status, submission.Status);
        Assert.Null(submission.SandboxOutputJson);
        AssertNothingPublished(fixture);
    }

    [Theory]
    [InlineData(SubmissionStatus.COMPLETED)]
    [InlineData(SubmissionStatus.FAILED)]
    [InlineData(SubmissionStatus.LLM_QUEUED)]
    [InlineData(SubmissionStatus.LLM_PROCESSING)]
    public async Task RoutingResult_AfterSubmissionMovedOn_IsIgnoredWithoutSideEffects(SubmissionStatus status)
    {
        using var fixture = new CoreApiTestFixture();
        var submissionId = await SeedSubmissionAsync(fixture, status);

        await RoutingConsumer(fixture).ProcessResultAsync(new RoutingResult(submissionId, "azure"), null, CancellationToken.None);

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(status, submission.Status);
        Assert.Equal("routing", submission.LlmBackend);
        AssertNothingPublished(fixture);
    }

    [Theory]
    [InlineData(SubmissionStatus.COMPLETED)]
    [InlineData(SubmissionStatus.FAILED)]
    public async Task LlmResult_ForTerminalSubmission_DoesNotOverwriteStoredResult(SubmissionStatus status)
    {
        using var fixture = new CoreApiTestFixture();
        var submissionId = await SeedSubmissionAsync(fixture, status, llmBackend: "local", feedback: "original feedback");

        await LlmConsumer(fixture).ProcessResultAsync(
            new LlmResult(submissionId, "success", "late feedback", new LlmTokenUsage(1, 1, 2), null, true),
            null,
            CancellationToken.None);

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(status, submission.Status);
        Assert.Equal("original feedback", submission.LlmFeedback);
        Assert.Null(submission.TaskSolved);
        AssertNothingPublished(fixture);
    }

    [Fact]
    public async Task Results_ForUnknownSubmission_AreIgnoredByAllConsumers()
    {
        using var fixture = new CoreApiTestFixture();
        var unknownId = Guid.NewGuid();

        await SandboxConsumer(fixture).ProcessResultAsync(CreateSandboxResult(unknownId), null, CancellationToken.None);
        await RoutingConsumer(fixture).ProcessResultAsync(new RoutingResult(unknownId, "local"), null, CancellationToken.None);
        await LlmConsumer(fixture).ProcessResultAsync(
            new LlmResult(unknownId, "success", "feedback", null, null, null), null, CancellationToken.None);

        AssertNothingPublished(fixture);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("")]
    public async Task RoutingResult_UnsupportedRouteWithoutError_MarksSubmissionFailed(string route)
    {
        using var fixture = new CoreApiTestFixture();
        var submissionId = await SeedSubmissionAsync(fixture, SubmissionStatus.ROUTING_QUEUED);

        await RoutingConsumer(fixture).ProcessResultAsync(new RoutingResult(submissionId, route), null, CancellationToken.None);

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(SubmissionStatus.FAILED, submission.Status);
        Assert.Contains("unsupported route", submission.ErrorMessage);
        Assert.Empty(fixture.TaskPublisher.PublishedLlmTasks);
        Assert.Equal("failed", Assert.Single(fixture.SubmissionEvents.PublishedNotifications).EventType);
    }

    [Theory]
    [InlineData("azure", "local", "azure")]
    [InlineData("local", "azure", "local")]
    [InlineData(" AZURE ", "local", "azure")]
    [InlineData("bogus", "local", "local")]
    [InlineData(null, "azure", "azure")]
    public async Task RoutingResult_ForceTarget_OverridesRouterOnlyWhenValid(
        string? forceTarget, string predictedRoute, string expectedBackend)
    {
        using var fixture = new CoreApiTestFixture();
        var submissionId = await SeedSubmissionAsync(fixture, SubmissionStatus.ROUTING_QUEUED);

        await RoutingConsumer(fixture, forceTarget).ProcessResultAsync(
            new RoutingResult(submissionId, predictedRoute), null, CancellationToken.None);

        var task = Assert.Single(fixture.TaskPublisher.PublishedLlmTasks);
        Assert.Equal(expectedBackend, task.Backend);
        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(expectedBackend, submission.LlmBackend);
        Assert.Equal(SubmissionStatus.LLM_QUEUED, submission.Status);
    }

    [Fact]
    public async Task SandboxResult_WorkerError_FailsSubmissionWithoutPublishingFurtherWork()
    {
        using var fixture = new CoreApiTestFixture();
        var submissionId = await SeedSubmissionAsync(fixture, SubmissionStatus.SANDBOX_PROCESSING, withSandboxOutput: false);

        await SandboxConsumer(fixture).ProcessResultAsync(
            CreateSandboxResult(submissionId, "worker-error:sandbox unavailable after retries"),
            null,
            CancellationToken.None);

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(SubmissionStatus.FAILED, submission.Status);
        Assert.Equal("sandbox unavailable after retries", submission.ErrorMessage);
        Assert.Empty(fixture.TaskPublisher.PublishedRoutingTasks);
        Assert.Empty(fixture.TaskPublisher.PublishedLlmTasks);
        Assert.Equal("failed", Assert.Single(fixture.SubmissionEvents.PublishedNotifications).EventType);
    }
}
