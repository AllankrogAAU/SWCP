using System.Text.Json;
using coreApi.Data;
using coreApi.Models;
using coreApi.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SWCP.Contracts;
using SWCP.Tests.Component;

namespace SWCP.Tests.Unit;

public sealed class LlmResultConsumerTests
{
    private static SandboxResult CreateSandboxResult(Guid submissionId) => new(
        submissionId,
        new CompilationResult(true, "", "", 0, 10),
        [],
        [new SandboxTestResult(false, "1", "2", 0, 5, 1.2)],
        "wrong-answer");

    [Fact]
    public async Task ProcessResultAsync_SuccessResult_CompletesSubmission()
    {
        using var fixture = new CoreApiTestFixture();
        var user = await fixture.SeedUserAsync("student-llm-ok", "Password123!", UserRole.Student);
        var assignmentId = Guid.NewGuid();
        var submissionId = Guid.NewGuid();

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            db.Assignments.Add(new Assignment
            {
                Id = assignmentId,
                Title = "Pointers",
                Description = "Fix the pointer bug",
                TaskFocus = "pointers",
                TestCasesJson = "[]",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            db.Submissions.Add(new Submission
            {
                Id = submissionId,
                UserId = user.Id,
                AssignmentId = assignmentId,
                SourceCode = "int main() { return 0; }",
                Action = "submit",
                LlmBackend = "local",
                Status = SubmissionStatus.LLM_QUEUED,
                SandboxOutputJson = JsonSerializer.Serialize(CreateSandboxResult(submissionId)),
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var consumer = new LlmResultConsumer(
            NullLogger<LlmResultConsumer>.Instance,
            null!,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Services.GetRequiredService<SubmissionEvents>());

        var result = new LlmResult(
            submissionId, "success", "Local hint", new LlmTokenUsage(10, 5, 15), null, false);
        await consumer.ProcessResultAsync(result, null, CancellationToken.None);
        await consumer.ProcessResultAsync(result, null, CancellationToken.None);

        using var verifyScope = fixture.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await verifyDb.Submissions.FindAsync(submissionId);
        Assert.NotNull(submission);
        Assert.Equal("local", submission.LlmBackend);
        Assert.Equal(SubmissionStatus.COMPLETED, submission.Status);
        Assert.Equal("Local hint", submission.LlmFeedback);
        Assert.False(submission.TaskSolved);
        Assert.Single(fixture.SubmissionEvents.PublishedNotifications);
    }

    [Fact]
    public async Task ProcessResultAsync_FailureResult_MarksSubmissionFailed()
    {
        using var fixture = new CoreApiTestFixture();
        var user = await fixture.SeedUserAsync("student-llm-fail", "Password123!", UserRole.Student);
        var assignmentId = Guid.NewGuid();
        var submissionId = Guid.NewGuid();

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            db.Assignments.Add(new Assignment
            {
                Id = assignmentId,
                Title = "Arrays",
                Description = "Sum array elements",
                TaskFocus = "arrays",
                TestCasesJson = "[]",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            db.Submissions.Add(new Submission
            {
                Id = submissionId,
                UserId = user.Id,
                AssignmentId = assignmentId,
                SourceCode = "int main() { return 0; }",
                Action = "submit",
                LlmBackend = "azure",
                Status = SubmissionStatus.LLM_QUEUED,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var consumer = new LlmResultConsumer(
            NullLogger<LlmResultConsumer>.Instance,
            null!,
            fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            fixture.Services.GetRequiredService<SubmissionEvents>());

        await consumer.ProcessResultAsync(
            new LlmResult(submissionId, "failed", null, null, "Provider error"),
            null,
            CancellationToken.None);

        using var verifyScope = fixture.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await verifyDb.Submissions.FindAsync(submissionId);
        Assert.NotNull(submission);
        Assert.Equal(SubmissionStatus.FAILED, submission.Status);
        Assert.Equal("Provider error", submission.ErrorMessage);
    }
}
