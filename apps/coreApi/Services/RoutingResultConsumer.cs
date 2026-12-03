using System.Diagnostics;
using System.Text.Json;
using coreApi.Data;
using coreApi.Models;
using Microsoft.EntityFrameworkCore;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using SWCP.Contracts;

namespace coreApi.Services;

public sealed class RoutingResultConsumer(
    ILogger<RoutingResultConsumer> logger,
    INatsJSContext jetStream,
    IServiceScopeFactory scopeFactory,
    NatsTaskPublisher publisher,
    SubmissionEvents events,
    IConfiguration? configuration = null) : BackgroundService
{
    private const ulong MaxDeliveryAttempts = 5;
    private static readonly ActivitySource ActivitySource = new("SWCP.CoreApi");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await jetStream.CreateOrUpdateStreamAsync(
            new StreamConfig(Messaging.RoutingResultsStream, [Messaging.RoutingResultSubject])
            {
                Retention = StreamConfigRetention.Workqueue,
                DuplicateWindow = TimeSpan.FromMinutes(10)
            }, stoppingToken);
        var consumer = await jetStream.CreateOrUpdateConsumerAsync(
            Messaging.RoutingResultsStream,
            new ConsumerConfig(Messaging.RoutingResultConsumer) { AckWait = TimeSpan.FromSeconds(30) },
            stoppingToken);

        await foreach (var message in consumer.ConsumeAsync<RoutingResult>(cancellationToken: stoppingToken))
        {
            message.EnsureSuccess();
            var result = message.Data;
            if (result is null)
            {
                await message.AckAsync(cancellationToken: stoppingToken);
                continue;
            }

            var traceParent = message.Headers?.TryGetLastValue(Messaging.TraceParentHeader, out var parent)
                == true ? parent : null;
            try
            {
                await ProcessResultAsync(result, traceParent, stoppingToken);
                await message.AckAsync(cancellationToken: stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                var deliveryCount = message.Metadata?.NumDelivered ?? 1UL;
                logger.LogError(exception,
                    "Failed to process routing result for submission {SubmissionId} (attempt {Attempt}/{MaxAttempts})",
                    result.SubmissionId, deliveryCount, MaxDeliveryAttempts);
                if (deliveryCount >= MaxDeliveryAttempts)
                {
                    await MarkSubmissionFailedAsync(result.SubmissionId, exception.Message, traceParent, stoppingToken);
                    await message.AckAsync(cancellationToken: stoppingToken);
                }
                else
                {
                    await message.NakAsync(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
        }
    }

    public async Task ProcessResultAsync(RoutingResult result, string? traceParent, CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity(
            "process routing.results",
            ActivityKind.Consumer,
            traceParent ?? string.Empty);

        await using var scope = scopeFactory.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var submission = await database.Submissions
            .Include(item => item.Assignment)
            .SingleOrDefaultAsync(item => item.Id == result.SubmissionId, cancellationToken);
        if (submission is null)
        {
            logger.LogWarning("Ignoring routing result for unknown submission {SubmissionId}", result.SubmissionId);
            return;
        }

        if (submission.Status is SubmissionStatus.COMPLETED or SubmissionStatus.FAILED or SubmissionStatus.LLM_QUEUED or SubmissionStatus.LLM_PROCESSING)
        {
            logger.LogInformation(
                "Ignoring duplicate or late routing result for submission {SubmissionId} ({Status})",
                submission.Id, submission.Status);
            return;
        }

        if (!string.IsNullOrWhiteSpace(result.Error) || result.Route is not ("azure" or "local"))
        {
            submission.Status = SubmissionStatus.FAILED;
            submission.ErrorMessage = string.IsNullOrWhiteSpace(result.Error)
                ? $"Automatic routing returned unsupported route '{result.Route}'."
                : $"Automatic routing failed: {result.Error}";
            submission.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync(cancellationToken);
            await events.PublishAsync(submission, "failed", submission.ErrorMessage, 100, cancellationToken, traceParent);
            return;
        }

        var assignment = submission.Assignment
            ?? throw new InvalidOperationException($"Assignment {submission.AssignmentId} was not found.");
        if (string.IsNullOrWhiteSpace(submission.SandboxOutputJson) ||
            JsonSerializer.Deserialize<SandboxResult>(submission.SandboxOutputJson) is not { } sandboxResult)
        {
            throw new InvalidOperationException($"Submission {submission.Id} has no sandbox result for prompt assembly.");
        }

        var forceTarget = configuration?["Routing:ForceTarget"]?.Trim().ToLowerInvariant();
        var effectiveRoute = forceTarget is "azure" or "local" ? forceTarget : result.Route!;
        if (forceTarget is "azure" or "local" && !string.Equals(forceTarget, result.Route, StringComparison.Ordinal))
        {
            logger.LogDebug(
                "Overriding router target {PredictedRoute} -> {ForcedRoute} for submission {SubmissionId}",
                result.Route, effectiveRoute, submission.Id);
        }

        submission.LlmBackend = effectiveRoute;
        submission.Status = SubmissionStatus.LLM_QUEUED;
        submission.UpdatedAtUtc = DateTimeOffset.UtcNow;
        await database.SaveChangesAsync(cancellationToken);

        var prompt = SubmissionPromptBuilder.Build(assignment, submission, sandboxResult);
        var queueTimer = Stopwatch.StartNew();
        await publisher.PublishLlmTaskAsync(
            new LlmTask(
                submission.Id,
                submission.LlmBackend,
                prompt.SystemPrompt,
                prompt.UserPrompt,
                prompt.Parameters,
                traceParent,
                prompt.EvaluationMode,
                prompt.SandboxFailed),
            cancellationToken);
        logger.LogInformation(
            "Pipeline stage queued {event_name} {stage} {submission_id} {trace_id} {queue_publish_ms} {status} {backend}",
            "pipeline.stage.queued", "llm", submission.Id,
            traceParent?.Split('-') is { Length: 4 } llmTraceParts ? llmTraceParts[1] : null,
            queueTimer.ElapsedMilliseconds, "queued", submission.LlmBackend);
        await events.PublishAsync(
            submission,
            "llm_queued",
            $"Routed submission to {submission.LlmBackend} LLM",
            75,
            cancellationToken,
            traceParent);
    }

    private async Task MarkSubmissionFailedAsync(
        Guid submissionId,
        string reason,
        string? traceParent,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            var submission = await database.Submissions
                .SingleOrDefaultAsync(item => item.Id == submissionId, cancellationToken);
            if (submission is null || submission.Status is SubmissionStatus.COMPLETED or SubmissionStatus.FAILED)
            {
                return;
            }

            submission.Status = SubmissionStatus.FAILED;
            submission.ErrorMessage = $"Failed to route submission: {reason}";
            submission.UpdatedAtUtc = DateTimeOffset.UtcNow;
            await database.SaveChangesAsync(cancellationToken);
            await events.PublishAsync(submission, "failed", submission.ErrorMessage, 100, cancellationToken, traceParent);
        }
        catch (Exception markException)
        {
            logger.LogError(markException, "Could not mark submission {SubmissionId} as failed after exhausting routing result retries", submissionId);
        }
    }
}
