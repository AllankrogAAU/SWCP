using System.Diagnostics;
using Microsoft.Extensions.Logging;
using SWCP.Contracts;

namespace llmWorker.Services;

public sealed class LlmTaskMessageHandler(
    ILogger logger,
    Func<LlmTask, CancellationToken, Task<LlmCompletion>> completeAsync,
    Func<SubmissionWorkStarted, string?, CancellationToken, Task> publishWorkStartedAsync,
    Func<LlmResult, string?, CancellationToken, Task> publishResultAsync,
    Func<LlmTask, CancellationToken, Task> publishDeadLetterAsync)
{
    public async Task HandleAsync(
        LlmTask task,
        ulong attempt,
        CancellationToken stoppingToken,
        Func<CancellationToken, Task> acknowledgeAsync,
        Func<TimeSpan, CancellationToken, Task> nakAsync)
    {
        var stageTimer = Stopwatch.StartNew();
        var traceId = task.TraceParent?.Split('-') is { Length: 4 } traceParts ? traceParts[1] : null;
        try
        {
            logger.LogInformation(
                "Pipeline stage started {event_name} {stage} {submission_id} {trace_id} {backend} {attempt} {status}",
                "pipeline.stage.started", "llm", task.SubmissionId, traceId, task.Backend, attempt, "processing");
            await publishWorkStartedAsync(new SubmissionWorkStarted(
                task.SubmissionId, "llm-worker", "llm", DateTimeOffset.UtcNow), task.TraceParent, stoppingToken);
            var completion = await completeAsync(task, stoppingToken);
            stageTimer.Stop();
            var promptTokens = completion.TokenUsage?.PromptTokens;
            var completionTokens = completion.TokenUsage?.CompletionTokens;
            var totalTokens = completion.TokenUsage?.TotalTokens;
            var tokensPerSec = completionTokens > 0 && stageTimer.ElapsedMilliseconds > 0
                ? Math.Round((double)completionTokens.Value / (stageTimer.ElapsedMilliseconds / 1000.0), 1)
                : 0.0;
            logger.LogInformation(
                "Pipeline stage completed {event_name} {stage} {submission_id} {trace_id} {duration_ms} {backend} {llm_target} {attempt} {status} {prompt_tokens} {completion_tokens} {total_tokens} {tokens_per_second}",
                "pipeline.stage.completed", "llm", task.SubmissionId, traceId, stageTimer.ElapsedMilliseconds,
                completion.BackendUsed ?? task.Backend, completion.Target ?? task.Backend, attempt, "completed", promptTokens, completionTokens, totalTokens,
                tokensPerSec);
            await publishResultAsync(new LlmResult(
                task.SubmissionId,
                "success",
                completion.FeedbackMarkdown,
                completion.TokenUsage,
                null,
                completion.TaskSolved), task.TraceParent, stoppingToken);
            await acknowledgeAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RetryableLlmException exception)
        {
            await LlmRetryPolicy.ExecuteAsync(
                attempt,
                exception.RetryDelay,
                async retryDelay =>
                {
                    LlmWorkerDiagnostics.LogRetrying(
                        logger, exception, task, attempt, stageTimer.ElapsedMilliseconds);
                    await nakAsync(retryDelay, stoppingToken);
                },
                async () =>
                {
                    LlmWorkerDiagnostics.LogFailed(
                        logger, exception, task, attempt, stageTimer.ElapsedMilliseconds);
                    await LlmRetryPolicy.HandleExhaustedAsync(
                        task,
                        exception,
                        deadLetterTask => publishDeadLetterAsync(deadLetterTask, stoppingToken),
                        result => publishResultAsync(result, task.TraceParent, stoppingToken),
                        () => acknowledgeAsync(stoppingToken));
                    logger.LogError(exception,
                        "LLM task exhausted retries and was moved to the DLQ for submission {SubmissionId}",
                        task.SubmissionId);
                });
        }
        catch (Exception exception)
        {
            LlmWorkerDiagnostics.LogFailed(
                logger, exception, task, attempt, stageTimer.ElapsedMilliseconds);
            try
            {
                await publishResultAsync(
                    new LlmResult(task.SubmissionId, "error", null, null, exception.Message),
                    task.TraceParent,
                    stoppingToken);
                await acknowledgeAsync(stoppingToken);
            }
            catch (Exception publishException)
            {
                logger.LogError(publishException,
                    "Could not publish failure result for submission {SubmissionId}",
                    task.SubmissionId);
                await nakAsync(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
