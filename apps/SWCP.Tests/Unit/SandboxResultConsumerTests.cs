using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SWCP.Contracts;
using SWCP.Tests.Component;

namespace SWCP.Tests.Unit;

public sealed class SandboxResultConsumerTests
{
    private static SandboxResult CreateSandboxResult(
        Guid submissionId,
        bool compiled = true,
        string? errorClassification = "success",
        params SandboxTestResult[] testResults) => new(
            submissionId,
            new CompilationResult(compiled, "", compiled ? "" : "error: syntax", compiled ? 0 : 1, 10),
            [],
            testResults,
            errorClassification);

    [Fact]
    public async Task ProcessResultAsync_RoutingBackend_PublishesRoutingTaskAndSetsRoutingQueued()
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
                Status = SubmissionStatus.SANDBOX_PROCESSING,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var consumer = new SandboxResultConsumer(
            NullLogger<SandboxResultConsumer>.Instance,
            null!,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.TaskPublisher,
            fixture.Services.GetRequiredService<SubmissionEvents>());

        await consumer.ProcessResultAsync(
            CreateSandboxResult(submissionId, compiled: true, "success", new SandboxTestResult(true, "ok", "", 0, 5, null)),
            null,
            CancellationToken.None);

        Assert.Empty(fixture.TaskPublisher.PublishedLlmTasks);
        var routingTask = Assert.Single(fixture.TaskPublisher.PublishedRoutingTasks);
        Assert.Equal(submissionId, routingTask.SubmissionId);
        Assert.Equal("pointers", routingTask.Category);
        Assert.Equal("int main() { return 0; }", routingTask.SourceCode);

        using var verifyScope = fixture.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await verifyDb.Submissions.FindAsync(submissionId);
        Assert.NotNull(submission);
        Assert.Equal("routing", submission.LlmBackend);
        Assert.Equal(SubmissionStatus.ROUTING_QUEUED, submission.Status);
    }

    [Theory]
    [InlineData("azure")]
    [InlineData("local")]
    public async Task ProcessResultAsync_ExplicitBackend_SkipsRouterAndPublishesLlmTaskDirectly(string explicitBackend)
    {
        using var fixture = new CoreApiTestFixture();
        var user = await fixture.SeedUserAsync($"student-{Guid.NewGuid():N}", "Password123!", UserRole.Student);
        var assignment = await fixture.SeedAssignmentAsync("Loops", "loops");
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
                LlmBackend = explicitBackend,
                Status = SubmissionStatus.SANDBOX_PROCESSING,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var consumer = new SandboxResultConsumer(
            NullLogger<SandboxResultConsumer>.Instance,
            null!,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.TaskPublisher,
            fixture.Services.GetRequiredService<SubmissionEvents>());

        await consumer.ProcessResultAsync(
            CreateSandboxResult(submissionId, compiled: false, "compile_error"),
            null,
            CancellationToken.None);

        Assert.Empty(fixture.TaskPublisher.PublishedRoutingTasks);
        var published = Assert.Single(fixture.TaskPublisher.PublishedLlmTasks);
        Assert.Equal(submissionId, published.SubmissionId);
        Assert.Equal(explicitBackend, published.Backend);

        using var verifyScope = fixture.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await verifyDb.Submissions.FindAsync(submissionId);
        Assert.NotNull(submission);
        Assert.Equal(SubmissionStatus.LLM_QUEUED, submission.Status);
    }
}
