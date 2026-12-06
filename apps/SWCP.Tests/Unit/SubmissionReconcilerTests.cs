using System.Reflection;
using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SWCP.Tests.Component;
using Testcontainers.PostgreSql;

namespace SWCP.Tests.Unit;

public sealed class SubmissionReconcilerTests
{
    [Fact]
    public async Task ReconcileOnceAsync_RetriesStaleQueuedSubmissionAfterPublishFailure()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("swcp_tests")
            .WithUsername("postgres")
            .WithPassword("postgres")
            .Build();
        await postgres.StartAsync();
        using var fixture = CoreApiTestFixture.CreatePostgres(postgres.GetConnectionString());
        var user = await fixture.SeedUserAsync(
            $"student-{Guid.NewGuid():N}", "Password123!", UserRole.Student);
        var assignment = await fixture.SeedAssignmentAsync("Retry recovery", "queues");
        var submissionId = Guid.NewGuid();

        using (var scope = fixture.Services.CreateScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            database.Submissions.Add(new Submission
            {
                Id = submissionId,
                UserId = user.Id,
                AssignmentId = assignment.Id,
                SourceCode = "int main() { return 0; }",
                Action = "submit",
                LlmBackend = "local",
                Status = SubmissionStatus.SANDBOX_QUEUED,
                CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
                UpdatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10)
            });
            await database.SaveChangesAsync();
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Reconciler:QueuedStuckAfterSeconds"] = "30"
            })
            .Build();
        var reconciler = new SubmissionReconciler(
            NullLogger<SubmissionReconciler>.Instance,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.TaskPublisher,
            fixture.Services.GetRequiredService<SubmissionEvents>(),
            configuration);

        fixture.TaskPublisher.NextSandboxPublishException =
            new InvalidOperationException("simulated NATS outage");
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => InvokeReconcileOnceAsync(reconciler));

        using (var verifyScope = fixture.Services.CreateScope())
        {
            var database = verifyScope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var submission = await database.Submissions.FindAsync(submissionId);
            Assert.NotNull(submission);
            Assert.Equal(SubmissionStatus.SANDBOX_QUEUED, submission.Status);
            Assert.Equal(0, submission.RetryCount);
        }

        await InvokeReconcileOnceAsync(reconciler);

        using (var verifyScope = fixture.Services.CreateScope())
        {
            var database = verifyScope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var submission = await database.Submissions.FindAsync(submissionId);
            Assert.NotNull(submission);
            Assert.Equal(SubmissionStatus.SANDBOX_QUEUED, submission.Status);
            Assert.Equal(1, submission.RetryCount);
        }

        var task = Assert.Single(fixture.TaskPublisher.PublishedSandboxTasks);
        Assert.Equal(submissionId, task.SubmissionId);
        var retryNotification = Assert.Single(fixture.SubmissionEvents.PublishedNotifications);
        Assert.Equal("retry", retryNotification.EventType);
    }

    private static async Task InvokeReconcileOnceAsync(SubmissionReconciler reconciler)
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
