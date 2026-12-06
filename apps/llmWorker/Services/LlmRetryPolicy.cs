using SWCP.Contracts;

namespace llmWorker.Services;

public static class LlmRetryPolicy
{
    public const int MaxDeliveries = 3;

    public static bool ShouldRetry(ulong deliveryCount) => deliveryCount < MaxDeliveries;

    public static Task ExecuteAsync(
        ulong deliveryCount,
        TimeSpan retryDelay,
        Func<TimeSpan, Task> retryAsync,
        Func<Task> exhaustedAsync) =>
        ShouldRetry(deliveryCount)
            ? retryAsync(retryDelay)
            : exhaustedAsync();

    public static async Task HandleExhaustedAsync(
        LlmTask task,
        RetryableLlmException exception,
        Func<LlmTask, Task> publishDeadLetterAsync,
        Func<LlmResult, Task> publishFailureAsync,
        Func<Task> acknowledgeAsync)
    {
        await publishDeadLetterAsync(task);
        await publishFailureAsync(new LlmResult(
            task.SubmissionId,
            "error",
            null,
            null,
            $"LLM retries exhausted: {exception.Message}"));
        await acknowledgeAsync();
    }
}
