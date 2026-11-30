using System.Text.Json;
using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SWCP.Contracts;
using SWCP.Tests.Component;

namespace SWCP.Tests.Unit;

public sealed class RoutingResultConsumerTests
{
    private static SandboxResult CreateSandboxResult(Guid submissionId) => new(
        submissionId,
        new CompilationResult(true, "", "", 0, 10),
        [],
        [new SandboxTestResult(false, "1", "2", 0, 5, 1.2)],
        "wrong-answer");

    [Theory]
    [InlineData("local")]
    [InlineData("azure")]
    public async Task ProcessResultAsync_ValidRoute_UpdatesBackendAndPublishesLlmTask(string route)
    {
        using var fixture = new CoreApiTestFixture();
        var user = await fixture.SeedUserAsync($"student-{Guid.NewGuid():N}", "Password123!", UserRole.Student);
        var assignment = await fixture.SeedAssignmentAsync("Pointers", "pointers");
        var submissionId = Guid.NewGuid();

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            db.Submissions.Add(new Submission
            {
                Id = submissionId,
                UserId = user.Id,
                AssignmentId = assignment.Id,
                SourceCode = "int main() { return 0; }",
                Action = "submit",
                LlmBackend = "routing",
                Status = SubmissionStatus.ROUTING_QUEUED,
                SandboxOutputJson = JsonSerializer.Serialize(CreateSandboxResult(submissionId)),
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var consumer = new RoutingResultConsumer(
            NullLogger<RoutingResultConsumer>.Instance,
            null!,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.TaskPublisher,
            fixture.Services.GetRequiredService<SubmissionEvents>());

        await consumer.ProcessResultAsync(new RoutingResult(submissionId, route), null, CancellationToken.None);

        var published = Assert.Single(fixture.TaskPublisher.PublishedLlmTasks);
        Assert.Equal(submissionId, published.SubmissionId);
        Assert.Equal(route, published.Backend);

        using var verifyScope = fixture.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await verifyDb.Submissions.FindAsync(submissionId);
        Assert.NotNull(submission);
        Assert.Equal(route, submission.LlmBackend);
        Assert.Equal(SubmissionStatus.LLM_QUEUED, submission.Status);
    }

    [Fact]
    public async Task ProcessResultAsync_RouterError_MarksSubmissionFailed()
    {
        using var fixture = new CoreApiTestFixture();
        var user = await fixture.SeedUserAsync($"student-{Guid.NewGuid():N}", "Password123!", UserRole.Student);
        var assignment = await fixture.SeedAssignmentAsync("Pointers", "pointers");
        var submissionId = Guid.NewGuid();

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            db.Submissions.Add(new Submission
            {
                Id = submissionId,
                UserId = user.Id,
                AssignmentId = assignment.Id,
                SourceCode = "int main() { return 0; }",
                Action = "submit",
                LlmBackend = "routing",
                Status = SubmissionStatus.ROUTING_QUEUED,
                SandboxOutputJson = JsonSerializer.Serialize(CreateSandboxResult(submissionId)),
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var consumer = new RoutingResultConsumer(
            NullLogger<RoutingResultConsumer>.Instance,
            null!,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.TaskPublisher,
            fixture.Services.GetRequiredService<SubmissionEvents>());

        await consumer.ProcessResultAsync(new RoutingResult(submissionId, null, "model unavailable"), null, CancellationToken.None);

        Assert.Empty(fixture.TaskPublisher.PublishedLlmTasks);
        using var verifyScope = fixture.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await verifyDb.Submissions.FindAsync(submissionId);
        Assert.NotNull(submission);
        Assert.Equal(SubmissionStatus.FAILED, submission.Status);
        Assert.Contains("model unavailable", submission.ErrorMessage);
    }
}
