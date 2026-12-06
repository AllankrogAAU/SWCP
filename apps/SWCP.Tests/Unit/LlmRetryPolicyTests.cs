using llmWorker.Services;
using Microsoft.Extensions.Logging;
using SWCP.Contracts;

namespace SWCP.Tests.Unit;

public sealed class LlmRetryPolicyTests
{
    private sealed class CapturingLogger : ILogger
    {
        public LogLevel Level { get; private set; }
        public Dictionary<string, object?> Fields { get; private set; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Level = logLevel;
            Fields = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(value => value.Key, value => value.Value)
                : [];
        }
    }

    /// <summary>
    /// Verifies the worker chooses delayed NAK for deliveries one and two, then selects the
    /// exhausted callback on delivery three and later. The same maximum configures JetStream's
    /// MaxDeliver, so the final callback is the worker's DLQ and explicit-failure path.
    /// </summary>
    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    public async Task ExecuteAsync_SelectsRetryOrExhaustedPath(ulong deliveryCount, bool shouldRetry)
    {
        var retryCount = 0;
        var exhaustedCount = 0;
        var requestedDelay = TimeSpan.Zero;
        var expectedDelay = TimeSpan.FromSeconds(5);

        await LlmRetryPolicy.ExecuteAsync(
            deliveryCount,
            expectedDelay,
            delay =>
            {
                retryCount++;
                requestedDelay = delay;
                return Task.CompletedTask;
            },
            () =>
            {
                exhaustedCount++;
                return Task.CompletedTask;
            });

        Assert.Equal(shouldRetry ? 1 : 0, retryCount);
        Assert.Equal(shouldRetry ? 0 : 1, exhaustedCount);
        Assert.Equal(shouldRetry ? expectedDelay : TimeSpan.Zero, requestedDelay);
    }

    /// <summary>
    /// Verifies exhaustion preserves the original task in the DLQ, publishes one explicit error
    /// result with the same submission ID and no success-shaped feedback, then acknowledges only
    /// after both publications complete.
    /// </summary>
    [Fact]
    public async Task HandleExhaustedAsync_PublishesDeadLetterAndFailureBeforeAcknowledging()
    {
        var task = new LlmTask(
            Guid.NewGuid(),
            "local",
            "system",
            "user",
            new LlmInferenceParameters(0.2, 100, 1.0));
        var exception = new RetryableLlmException(
            TimeSpan.FromSeconds(5),
            new HttpRequestException("provider unavailable"));
        var operations = new List<string>();
        LlmTask? deadLetterTask = null;
        LlmResult? failureResult = null;

        await LlmRetryPolicy.HandleExhaustedAsync(
            task,
            exception,
            deadLetter =>
            {
                operations.Add("dead-letter");
                deadLetterTask = deadLetter;
                return Task.CompletedTask;
            },
            result =>
            {
                operations.Add("failure-result");
                failureResult = result;
                return Task.CompletedTask;
            },
            () =>
            {
                operations.Add("acknowledge");
                return Task.CompletedTask;
            });

        Assert.Equal(task, deadLetterTask);
        Assert.NotNull(failureResult);
        Assert.Equal(task.SubmissionId, failureResult!.SubmissionId);
        Assert.Equal("error", failureResult.Status);
        Assert.Null(failureResult.FeedbackMarkdown);
        Assert.Null(failureResult.TokenUsage);
        Assert.Contains("retries exhausted", failureResult.Error);
        Assert.Equal(new[] { "dead-letter", "failure-result", "acknowledge" }, operations);
    }

    /// <summary>
    /// Verifies retry log events retain the identifiers needed to correlate an attempt with its
    /// submission and pipeline stage, plus the retry delay and failure type needed to diagnose it.
    /// </summary>
    [Fact]
    public void LogRetrying_IncludesStructuredSubmissionAndRetryContext()
    {
        var logger = new CapturingLogger();
        var submissionId = Guid.NewGuid();
        var task = new LlmTask(
            submissionId,
            "local",
            "system",
            "user",
            new LlmInferenceParameters(0.2, 100, 1.0),
            TraceParent: "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01");
        var exception = new RetryableLlmException(
            TimeSpan.FromSeconds(5),
            new HttpRequestException("provider unavailable"));

        LlmWorkerDiagnostics.LogRetrying(logger, exception, task, 2, 125);

        Assert.Equal(LogLevel.Warning, logger.Level);
        Assert.Equal("pipeline.stage.retrying", logger.Fields["event_name"]);
        Assert.Equal("llm", logger.Fields["stage"]);
        Assert.Equal(submissionId, logger.Fields["submission_id"]);
        Assert.Equal("0123456789abcdef0123456789abcdef", logger.Fields["trace_id"]);
        Assert.Equal("local", logger.Fields["backend"]);
        Assert.Equal(2UL, logger.Fields["attempt"]);
        Assert.Equal("retrying", logger.Fields["status"]);
        Assert.Equal(5000.0, logger.Fields["retry_delay_ms"]);
        Assert.Equal(nameof(RetryableLlmException), logger.Fields["error_type"]);
    }

    /// <summary>
    /// Verifies terminal provider failures retain the submission, stage, attempt, backend, and
    /// error type as structured fields so an operator can find the failing work without parsing
    /// free-form feedback or exposing provider credentials.
    /// </summary>
    [Fact]
    public void LogFailed_IncludesStructuredSubmissionAndFailureContext()
    {
        var logger = new CapturingLogger();
        var submissionId = Guid.NewGuid();
        var task = new LlmTask(
            submissionId,
            "azure",
            "system",
            "user",
            new LlmInferenceParameters(0.2, 100, 1.0),
            TraceParent: "00-abcdef0123456789abcdef0123456789-0123456789abcdef-01");
        var exception = new HttpRequestException("provider rejected request");

        LlmWorkerDiagnostics.LogFailed(logger, exception, task, 3, 250);

        Assert.Equal(LogLevel.Error, logger.Level);
        Assert.Equal("pipeline.stage.failed", logger.Fields["event_name"]);
        Assert.Equal("llm", logger.Fields["stage"]);
        Assert.Equal(submissionId, logger.Fields["submission_id"]);
        Assert.Equal("abcdef0123456789abcdef0123456789", logger.Fields["trace_id"]);
        Assert.Equal("azure", logger.Fields["backend"]);
        Assert.Equal(3UL, logger.Fields["attempt"]);
        Assert.Equal("failed", logger.Fields["status"]);
        Assert.Equal(nameof(HttpRequestException), logger.Fields["error_type"]);
    }
}
