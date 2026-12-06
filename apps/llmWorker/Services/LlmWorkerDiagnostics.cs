using Microsoft.Extensions.Logging;
using SWCP.Contracts;

namespace llmWorker.Services;

public static class LlmWorkerDiagnostics
{
    public static void LogRetrying(
        ILogger logger,
        RetryableLlmException exception,
        LlmTask task,
        ulong attempt,
        long durationMilliseconds)
    {
        logger.LogWarning(exception,
            "Pipeline stage retrying {event_name} {stage} {submission_id} {trace_id} {duration_ms} {backend} {attempt} {status} {retry_delay_ms} {error_type}",
            "pipeline.stage.retrying", "llm", task.SubmissionId, GetTraceId(task),
            durationMilliseconds, task.Backend, attempt, "retrying",
            exception.RetryDelay.TotalMilliseconds, exception.GetType().Name);
    }

    public static void LogFailed(
        ILogger logger,
        Exception exception,
        LlmTask task,
        ulong attempt,
        long durationMilliseconds)
    {
        logger.LogError(exception,
            "Pipeline stage failed {event_name} {stage} {submission_id} {trace_id} {duration_ms} {backend} {attempt} {status} {error_type}",
            "pipeline.stage.failed", "llm", task.SubmissionId, GetTraceId(task),
            durationMilliseconds, task.Backend, attempt, "failed", exception.GetType().Name);
    }

    private static string? GetTraceId(LlmTask task) =>
        task.TraceParent?.Split('-') is { Length: 4 } traceParts ? traceParts[1] : null;
}
