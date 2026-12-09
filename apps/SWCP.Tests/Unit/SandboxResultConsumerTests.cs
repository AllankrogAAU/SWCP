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
    public void ClassifySandboxError_MapsAllCanonicalSandboxOutcomes()
    {
        var id = Guid.NewGuid();

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.CompileError,
            SandboxErrorClassifier.Classify(CreateSandboxResult(id, compiled: false, "compile_error;compiler-flags-not-yet-applied")));

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.CompileTimeout,
            SandboxErrorClassifier.Classify(CreateSandboxResult(id, compiled: false, "compile_timeout;compiler-flags-not-yet-applied")));

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.RuntimeTimeout,
            SandboxErrorClassifier.Classify(CreateSandboxResult(
                id,
                compiled: true,
                "run_timeout;compiler-flags-not-yet-applied",
                new SandboxTestResult(false, "", "", 124, 2000, null))));

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.RuntimeTimeout,
            SandboxErrorClassifier.Classify(CreateSandboxResult(
                id,
                compiled: true,
                "success",
                new SandboxTestResult(false, "", "", 124, 2000, null))));

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.RuntimeCrash,
            SandboxErrorClassifier.Classify(CreateSandboxResult(
                id,
                compiled: true,
                "success",
                new SandboxTestResult(false, "", "Segmentation fault", 139, 5, null))));

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.RuntimeError,
            SandboxErrorClassifier.Classify(CreateSandboxResult(
                id,
                compiled: true,
                "success",
                new SandboxTestResult(false, "", "", 1, 5, null))));

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.WrongOutput,
            SandboxErrorClassifier.Classify(CreateSandboxResult(
                id,
                compiled: true,
                "success",
                new SandboxTestResult(false, "1", "", 0, 5, null))));

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.NoError,
            SandboxErrorClassifier.Classify(CreateSandboxResult(
                id,
                compiled: true,
                "success",
                new SandboxTestResult(true, "42", "", 0, 5, null))));

        Assert.Equal(
            SandboxErrorClassifier.ErrorTypes.NoError,
            SandboxErrorClassifier.Classify(CreateSandboxResult(id, compiled: true, "success")));
    }

    [Theory]
    [InlineData(true, "success", 0, true, "no_error")]
    [InlineData(true, "success", 0, false, "wrong_output")]
    [InlineData(true, "success", 139, false, "runtime_crash")]
    [InlineData(false, "compile_error", null, false, "compile_error")]
    public async Task ProcessResultAsync_RoutingBackend_PublishesClassifiedCategoryAndSetsRoutingQueued(
        bool compiled,
        string errorClassification,
        int? exitCode,
        bool passed,
        string expectedCategory)
    {
        using var fixture = new CoreApiTestFixture();
        var user = await fixture.SeedUserAsync($"student-{Guid.NewGuid():N}", "Password123!", UserRole.Student);
        var assignment = await fixture.SeedAssignmentAsync("Pointers", "Check pointer dereferences");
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

        var tests = compiled
            ? new[] { new SandboxTestResult(passed, "ok", "", exitCode, 5, null) }
            : Array.Empty<SandboxTestResult>();

        await consumer.ProcessResultAsync(
            CreateSandboxResult(submissionId, compiled, errorClassification, tests),
            null,
            CancellationToken.None);

        Assert.Empty(fixture.TaskPublisher.PublishedLlmTasks);
        var routingTask = Assert.Single(fixture.TaskPublisher.PublishedRoutingTasks);
        Assert.Equal(submissionId, routingTask.SubmissionId);
        Assert.Equal(expectedCategory, routingTask.Sandbox.ErrorClassification);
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

        var result = CreateSandboxResult(submissionId, compiled: false, "compile_error");
        await consumer.ProcessResultAsync(result, null, CancellationToken.None);
        await consumer.ProcessResultAsync(result, null, CancellationToken.None);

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
