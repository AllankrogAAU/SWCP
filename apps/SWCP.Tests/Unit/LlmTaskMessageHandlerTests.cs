using System.Net;
using System.Text;
using llmWorker.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SWCP.Contracts;

namespace SWCP.Tests.Unit;

public sealed class LlmTaskMessageHandlerTests
{
    private sealed class FixedResponseHandler(string responseBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            });
    }

    private sealed class FixedResponseHttpClientFactory(string responseBody) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(new FixedResponseHandler(responseBody))
            {
                BaseAddress = new Uri("http://local-llm.test")
            };
    }

    private static LlmTask CreateTask() =>
        new(
            Guid.NewGuid(),
            "local",
            "system prompt",
            "user prompt",
            new LlmInferenceParameters(0.2, 100, 1.0));

    private static LlmTaskMessageHandler CreateHandler(
        Func<LlmTask, CancellationToken, Task<LlmCompletion>> completeAsync,
        List<LlmResult> results,
        List<LlmTask> deadLetters,
        List<SubmissionWorkStarted>? started = null,
        List<string>? operations = null) =>
        new(
            NullLogger<LlmTaskMessageHandler>.Instance,
            completeAsync,
            (workStarted, _, _) =>
            {
                started?.Add(workStarted);
                return Task.CompletedTask;
            },
            (result, _, _) =>
            {
                results.Add(result);
                operations?.Add("result");
                return Task.CompletedTask;
            },
            (task, _) =>
            {
                deadLetters.Add(task);
                operations?.Add("dead-letter");
                return Task.CompletedTask;
            });

    /// <summary>
    /// Simulates two JetStream deliveries through the same handler used by Worker: a transient
    /// first failure must NAK with its delay and publish no result; the next delivery then succeeds
    /// and is acknowledged exactly once.
    /// </summary>
    [Fact]
    public async Task HandleAsync_TransientFailureIsNakedThenRedeliverySucceeds()
    {
        var task = CreateTask();
        var providerCalls = 0;
        var results = new List<LlmResult>();
        var deadLetters = new List<LlmTask>();
        var started = new List<SubmissionWorkStarted>();
        var nakDelays = new List<TimeSpan>();
        var acknowledgements = 0;
        var handler = CreateHandler(
            (_, _) =>
            {
                providerCalls++;
                if (providerCalls == 1)
                {
                    throw new RetryableLlmException(
                        TimeSpan.FromSeconds(7),
                        new HttpRequestException("temporary provider failure"));
                }

                return Task.FromResult(new LlmCompletion(
                    "Provider recovered.",
                    new LlmTokenUsage(5, 3, 8),
                    true,
                    "primary",
                    "local"));
            },
            results,
            deadLetters,
            started);
        Task AcknowledgeAsync(CancellationToken _)
        {
            acknowledgements++;
            return Task.CompletedTask;
        }
        Task NakAsync(TimeSpan delay, CancellationToken _)
        {
            nakDelays.Add(delay);
            return Task.CompletedTask;
        }

        await handler.HandleAsync(task, 1, CancellationToken.None, AcknowledgeAsync, NakAsync);

        Assert.Equal(new[] { TimeSpan.FromSeconds(7) }, nakDelays);
        Assert.Empty(results);
        Assert.Empty(deadLetters);
        Assert.Equal(0, acknowledgements);

        await handler.HandleAsync(task, 2, CancellationToken.None, AcknowledgeAsync, NakAsync);

        Assert.Equal(2, providerCalls);
        Assert.Equal(2, started.Count);
        Assert.Single(results);
        Assert.Equal(task.SubmissionId, results[0].SubmissionId);
        Assert.Equal("success", results[0].Status);
        Assert.Equal("Provider recovered.", results[0].FeedbackMarkdown);
        Assert.Empty(deadLetters);
        Assert.Single(nakDelays);
        Assert.Equal(1, acknowledgements);
    }

    /// <summary>
    /// Exercises the actual processor and worker handler together: malformed provider JSON must
    /// become one explicit error result with no feedback, never a success result or DLQ task.
    /// </summary>
    [Fact]
    public async Task HandleAsync_MalformedProviderResponsePublishesExplicitFailure()
    {
        const string responseBody = """
            {
              "choices": [{
                "finish_reason": "stop",
                "message": { "content": "not-json" }
              }]
            }
            """;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalLlm:ModelName"] = "test-model"
            })
            .Build();
        var processor = new LlmTaskProcessor(
            configuration,
            new FixedResponseHttpClientFactory(responseBody));
        var results = new List<LlmResult>();
        var deadLetters = new List<LlmTask>();
        var acknowledgements = 0;
        var handler = CreateHandler(processor.CompleteAsync, results, deadLetters);

        await handler.HandleAsync(
            CreateTask(),
            1,
            CancellationToken.None,
            _ =>
            {
                acknowledgements++;
                return Task.CompletedTask;
            },
            (_, _) => Task.CompletedTask);

        var result = Assert.Single(results);
        Assert.Equal("error", result.Status);
        Assert.Null(result.FeedbackMarkdown);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Empty(deadLetters);
        Assert.Equal(1, acknowledgements);
    }

    /// <summary>
    /// Replays three transient failures through the Worker handler. The first two deliveries are
    /// NAKed; the final delivery is placed in the DLQ, emits an explicit terminal error, and is
    /// acknowledged only after both publications.
    /// </summary>
    [Fact]
    public async Task HandleAsync_ExhaustedProviderFailuresDeadLetterAndPublishTerminalResult()
    {
        var task = CreateTask();
        var providerCalls = 0;
        var results = new List<LlmResult>();
        var deadLetters = new List<LlmTask>();
        var operations = new List<string>();
        var nakDelays = new List<TimeSpan>();
        var acknowledgements = 0;
        var handler = CreateHandler(
            (_, _) =>
            {
                providerCalls++;
                throw new RetryableLlmException(
                    TimeSpan.FromSeconds(5),
                    new HttpRequestException("provider unavailable"));
            },
            results,
            deadLetters,
            operations: operations);

        for (ulong attempt = 1; attempt <= LlmRetryPolicy.MaxDeliveries; attempt++)
        {
            await handler.HandleAsync(
                task,
                attempt,
                CancellationToken.None,
                _ =>
                {
                    operations.Add("acknowledge");
                    acknowledgements++;
                    return Task.CompletedTask;
                },
                (delay, _) =>
                {
                    nakDelays.Add(delay);
                    return Task.CompletedTask;
                });
        }

        Assert.Equal(3, providerCalls);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5) }, nakDelays);
        Assert.Equal(1, acknowledgements);
        Assert.Equal(task, Assert.Single(deadLetters));
        var result = Assert.Single(results);
        Assert.Equal(task.SubmissionId, result.SubmissionId);
        Assert.Equal("error", result.Status);
        Assert.Null(result.FeedbackMarkdown);
        Assert.Contains("retries exhausted", result.Error);
        Assert.Equal(new[] { "dead-letter", "result", "acknowledge" }, operations);
    }
}
