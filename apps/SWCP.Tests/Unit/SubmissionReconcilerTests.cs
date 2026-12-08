using System.Reflection;
using System.Text.Json;
using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using SWCP.Contracts;
using SWCP.Tests.Component;
using Testcontainers.PostgreSql;

namespace SWCP.Tests.Unit;

/// <summary>
/// One PostgreSQL container shared by the reconciler tests. The reconciler selects stale work
/// with FOR UPDATE SKIP LOCKED, so these tests need a real PostgreSQL rather than the in-memory
/// provider. Each test gets its own database so their submissions cannot interfere.
/// </summary>
public sealed class PostgresContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:16-alpine")
        .WithDatabase("swcp_tests")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public string NewDatabase() => new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
    {
        Database = $"swcp_{Guid.NewGuid():N}"
    }.ConnectionString;
}

public sealed class SubmissionReconcilerTests(PostgresContainerFixture postgres)
    : IClassFixture<PostgresContainerFixture>
{
    private static readonly DateTimeOffset LongAgo = DateTimeOffset.UtcNow.AddMinutes(-30);

    [Fact]
    public async Task ReconcileOnceAsync_RetriesStaleQueuedSubmissionAfterPublishFailure()
    {
        using var fixture = CoreApiTestFixture.CreatePostgres(postgres.NewDatabase());
        var submissionId = await SeedAsync(fixture, SubmissionStatus.SANDBOX_QUEUED, updatedAt: DateTimeOffset.UtcNow.AddMinutes(-10));
        var reconciler = CreateReconciler(fixture);

        fixture.TaskPublisher.NextSandboxPublishException =
            new InvalidOperationException("simulated NATS outage");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReconcileOnceAsync(reconciler));

        var afterFailure = await LoadAsync(fixture, submissionId);
        Assert.Equal(SubmissionStatus.SANDBOX_QUEUED, afterFailure.Status);
        Assert.Equal(0, afterFailure.RetryCount);

        await ReconcileOnceAsync(reconciler);

        var afterRetry = await LoadAsync(fixture, submissionId);
        Assert.Equal(SubmissionStatus.SANDBOX_QUEUED, afterRetry.Status);
        Assert.Equal(1, afterRetry.RetryCount);
        var task = Assert.Single(fixture.TaskPublisher.PublishedSandboxTasks);
        Assert.Equal(submissionId, task.SubmissionId);
        Assert.Equal("retry", Assert.Single(fixture.SubmissionEvents.PublishedNotifications).EventType);
    }

    [Theory]
    [InlineData(SubmissionStatus.LLM_QUEUED)]
    [InlineData(SubmissionStatus.LLM_PROCESSING)]
    public async Task StaleLlmStage_IsFailedDirectlyWithoutRepublishing(SubmissionStatus status)
    {
        using var fixture = CoreApiTestFixture.CreatePostgres(postgres.NewDatabase());
        var submissionId = await SeedAsync(fixture, status, llmBackend: "azure");

        await ReconcileOnceAsync(CreateReconciler(fixture));

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(SubmissionStatus.FAILED, submission.Status);
        Assert.Contains("Timed out waiting for AI feedback", submission.ErrorMessage);
        Assert.Empty(fixture.TaskPublisher.PublishedSandboxTasks);
        Assert.Empty(fixture.TaskPublisher.PublishedRoutingTasks);
        Assert.Empty(fixture.TaskPublisher.PublishedLlmTasks);
        Assert.Equal("failed", Assert.Single(fixture.SubmissionEvents.PublishedNotifications).EventType);
    }

    [Theory]
    [InlineData(SubmissionStatus.SANDBOX_QUEUED, "sandbox evaluation")]
    [InlineData(SubmissionStatus.SANDBOX_PROCESSING, "sandbox evaluation")]
    [InlineData(SubmissionStatus.ROUTING_QUEUED, "AI routing")]
    public async Task StaleSubmission_AtRetryLimit_IsFailedInsteadOfRequeued(SubmissionStatus status, string expectedStage)
    {
        using var fixture = CoreApiTestFixture.CreatePostgres(postgres.NewDatabase());
        var submissionId = await SeedAsync(fixture, status, retryCount: 3);

        await ReconcileOnceAsync(CreateReconciler(fixture));

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(SubmissionStatus.FAILED, submission.Status);
        Assert.Contains(expectedStage, submission.ErrorMessage);
        Assert.Equal(3, submission.RetryCount);
        Assert.Empty(fixture.TaskPublisher.PublishedSandboxTasks);
        Assert.Empty(fixture.TaskPublisher.PublishedRoutingTasks);
    }

    [Fact]
    public async Task StaleRoutingSubmission_IsRepublishedToRouterWithIncrementedAttempt()
    {
        using var fixture = CoreApiTestFixture.CreatePostgres(postgres.NewDatabase());
        var submissionId = await SeedAsync(fixture, SubmissionStatus.ROUTING_QUEUED, withSandboxOutput: true);

        await ReconcileOnceAsync(CreateReconciler(fixture));

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(SubmissionStatus.ROUTING_QUEUED, submission.Status);
        Assert.Equal(1, submission.RetryCount);
        var task = Assert.Single(fixture.TaskPublisher.PublishedRoutingTasks);
        Assert.Equal(submissionId, task.SubmissionId);
        Assert.Empty(fixture.TaskPublisher.PublishedSandboxTasks);
        Assert.Equal("retry", Assert.Single(fixture.SubmissionEvents.PublishedNotifications).EventType);
    }

    [Fact]
    public async Task StaleRoutingSubmission_WithoutSandboxOutput_IsFailed()
    {
        using var fixture = CoreApiTestFixture.CreatePostgres(postgres.NewDatabase());
        var submissionId = await SeedAsync(fixture, SubmissionStatus.ROUTING_QUEUED, withSandboxOutput: false);

        await ReconcileOnceAsync(CreateReconciler(fixture));

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(SubmissionStatus.FAILED, submission.Status);
        Assert.Contains("Missing sandbox output", submission.ErrorMessage);
        Assert.Empty(fixture.TaskPublisher.PublishedRoutingTasks);
    }

    [Theory]
    [InlineData(SubmissionStatus.SANDBOX_QUEUED)]
    [InlineData(SubmissionStatus.LLM_QUEUED)]
    [InlineData(SubmissionStatus.COMPLETED)]
    [InlineData(SubmissionStatus.FAILED)]
    public async Task RecentOrTerminalSubmission_IsLeftUntouched(SubmissionStatus status)
    {
        using var fixture = CoreApiTestFixture.CreatePostgres(postgres.NewDatabase());
        var isTerminal = status is SubmissionStatus.COMPLETED or SubmissionStatus.FAILED;
        var submissionId = await SeedAsync(
            fixture, status, updatedAt: isTerminal ? LongAgo : DateTimeOffset.UtcNow);

        await ReconcileOnceAsync(CreateReconciler(fixture));

        var submission = await LoadAsync(fixture, submissionId);
        Assert.Equal(status, submission.Status);
        Assert.Equal(0, submission.RetryCount);
        Assert.Empty(fixture.TaskPublisher.PublishedSandboxTasks);
        Assert.Empty(fixture.TaskPublisher.PublishedRoutingTasks);
        Assert.Empty(fixture.SubmissionEvents.PublishedNotifications);
    }

    private static async Task<Guid> SeedAsync(
        CoreApiTestFixture fixture,
        SubmissionStatus status,
        string llmBackend = "routing",
        int retryCount = 0,
        bool withSandboxOutput = false,
        DateTimeOffset? updatedAt = null)
    {
        var user = await fixture.SeedUserAsync($"student-{Guid.NewGuid():N}", "Password123!", UserRole.Student);
        var assignment = await fixture.SeedAssignmentAsync("Retry recovery", "queues");
        var submissionId = Guid.NewGuid();
        var timestamp = updatedAt ?? LongAgo;

        using var scope = fixture.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        database.Submissions.Add(new Submission
        {
            Id = submissionId,
            UserId = user.Id,
            AssignmentId = assignment.Id,
            SourceCode = "int main() { return 0; }",
            Action = "submit",
            LlmBackend = llmBackend,
            Status = status,
            RetryCount = retryCount,
            SandboxOutputJson = withSandboxOutput
                ? JsonSerializer.Serialize(new SandboxResult(
                    submissionId,
                    new CompilationResult(true, "", "", 0, 10),
                    [],
                    [new SandboxTestResult(false, "1", "2", 0, 5, 1.2)],
                    "success"))
                : null,
            CreatedAtUtc = timestamp,
            UpdatedAtUtc = timestamp
        });
        await database.SaveChangesAsync();
        return submissionId;
    }

    private static async Task<Submission> LoadAsync(CoreApiTestFixture fixture, Guid submissionId)
    {
        using var scope = fixture.Services.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await database.Submissions.FindAsync(submissionId);
        Assert.NotNull(submission);
        return submission;
    }

    private static SubmissionReconciler CreateReconciler(CoreApiTestFixture fixture) => new(
        NullLogger<SubmissionReconciler>.Instance,
        fixture.Services.GetRequiredService<IServiceScopeFactory>(),
        fixture.TaskPublisher,
        fixture.Services.GetRequiredService<SubmissionEvents>(),
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Reconciler:QueuedStuckAfterSeconds"] = "30",
                ["Reconciler:SandboxProcessingStuckAfterSeconds"] = "30",
                ["Reconciler:LlmStuckAfterSeconds"] = "60"
            })
            .Build());

    private static async Task ReconcileOnceAsync(SubmissionReconciler reconciler)
    {
        var method = typeof(SubmissionReconciler).GetMethod(
            "RequeueStuckSubmissionsAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Reconciliation method was not found.");
        var task = method.Invoke(reconciler, [CancellationToken.None]) as Task
            ?? throw new InvalidOperationException("Reconciliation method did not return a task.");
        await task;
    }
}
