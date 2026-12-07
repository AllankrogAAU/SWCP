using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using llmWorker;
using llmWorker.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Client.Serializers.Json;
using SWCP.Contracts;

namespace SWCP.Tests.Integration;

/// <summary>
/// Runs only when SWCP_NATS_TEST_URL points at a disposable NATS server with JetStream
/// enabled. The tests delete and recreate the LLM_* streams, so never point this at a
/// server that real workers use.
/// </summary>
public sealed class NatsFactAttribute : FactAttribute
{
    public const string UrlVariable = "SWCP_NATS_TEST_URL";

    public NatsFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(UrlVariable)))
        {
            Skip = $"Set {UrlVariable} to a disposable NATS JetStream server (e.g. nats://localhost:14222) to run.";
        }
    }
}

/// <summary>
/// Drives the real llmWorker.Worker against a real JetStream server with a fake LLM HTTP
/// endpoint: success, retry, dead-lettering, malformed output, timeouts, invalid payloads
/// and duplicate delivery. No model, credentials or cluster are needed.
/// </summary>
public sealed class LlmWorkerNatsTests : IAsyncLifetime
{
    private static readonly TimeSpan ResultTimeout = TimeSpan.FromSeconds(60);

    private readonly string _url = Environment.GetEnvironmentVariable(NatsFactAttribute.UrlVariable) ?? "nats://localhost:4222";
    private readonly ListLogger<Worker> _logger = new();
    private NatsConnection _testConnection = null!;
    private NatsJSContext _js = null!;
    private NatsConnection? _workerConnection;
    private Worker? _worker;
    private int _completionCalls;

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(NatsFactAttribute.UrlVariable)))
        {
            return;
        }

        _testConnection = new NatsConnection(new NatsOpts { Url = _url });
        _js = new NatsJSContext(_testConnection);
        foreach (var stream in new[] { Messaging.LlmTasksStream, Messaging.LlmResultsStream, Messaging.LlmTasksDlqStream })
        {
            try
            {
                await _js.DeleteStreamAsync(stream);
            }
            catch (NatsJSApiException exception) when (exception.Error.Code == 404)
            {
            }
        }
    }

    public async Task DisposeAsync()
    {
        if (_worker is not null)
        {
            await _worker.StopAsync(CancellationToken.None);
            _worker.Dispose();
        }

        if (_workerConnection is not null)
        {
            await _workerConnection.DisposeAsync();
        }

        if (_testConnection is not null)
        {
            await _testConnection.DisposeAsync();
        }
    }

    // -------------------------------------------------------------------------------- tests

    [NatsFact]
    public async Task Success_PublishesResultWithTraceParentAndDeduplicationId()
    {
        await StartWorkerAsync((_, _) => Task.FromResult(Completion("""{"feedback":"Looks good","taskSolved":true}""")));
        var task = NewTask();

        await PublishTaskAsync(task);
        var result = await NextResultAsync();

        Assert.Equal("success", result.Data!.Status);
        Assert.Equal("Looks good", result.Data.FeedbackMarkdown);
        Assert.True(result.Data.TaskSolved);
        Assert.Equal(task.TraceParent, result.Headers![Messaging.TraceParentHeader].ToString());
        Assert.Equal($"{task.SubmissionId:D}-llm-result", result.Headers!["Nats-Msg-Id"].ToString());
        Assert.Equal(1, _completionCalls);
        await WaitUntilAsync(async () => await CountAsync(Messaging.LlmTasksStream) == 0, "task to be acknowledged");

        var completed = _logger.Find("pipeline.stage.completed", task.SubmissionId);
        Assert.NotNull(completed);
        Assert.Equal("llm", completed!["stage"]);
        Assert.Equal(TraceId(task), completed["trace_id"]);
    }

    [NatsFact]
    public async Task TransientErrorThenSuccess_IsRedeliveredAndCompletes()
    {
        await StartWorkerAsync((call, _) => Task.FromResult(call == 1
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Completion("""{"feedback":"Second try","taskSolved":null}""")));
        var task = NewTask();

        await PublishTaskAsync(task);
        var result = await NextResultAsync();

        Assert.Equal("success", result.Data!.Status);
        Assert.Equal("Second try", result.Data.FeedbackMarkdown);
        Assert.Equal(2, _completionCalls);
        Assert.Equal(0, await CountAsync(Messaging.LlmTasksDlqStream));

        var retrying = _logger.Find("pipeline.stage.retrying", task.SubmissionId);
        Assert.NotNull(retrying);
        Assert.Equal(1UL, retrying!["attempt"]);
    }

    [NatsFact]
    public async Task TransientErrorOnEveryAttempt_IsDeadLetteredAfterThirdDelivery()
    {
        await StartWorkerAsync((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var task = NewTask();

        await PublishTaskAsync(task);
        var result = await NextResultAsync();

        Assert.Equal("error", result.Data!.Status);
        Assert.StartsWith("LLM retries exhausted", result.Data.Error);
        Assert.Null(result.Data.FeedbackMarkdown);
        Assert.Equal(3, _completionCalls);

        await WaitUntilAsync(async () => await CountAsync(Messaging.LlmTasksDlqStream) == 1, "task in the dead-letter stream");
        var deadLettered = await FirstDeadLetterAsync();
        var dlqTask = NatsJsonSerializer<LlmTask>.Default.Deserialize(new System.Buffers.ReadOnlySequence<byte>(deadLettered));
        Assert.Equal(task.SubmissionId, dlqTask!.SubmissionId);

        var failed = _logger.Find("pipeline.stage.failed", task.SubmissionId);
        Assert.NotNull(failed);
        Assert.Equal("llm", failed!["stage"]);
        Assert.Equal(3UL, failed["attempt"]);
        Assert.Equal(nameof(RetryableLlmException), failed["error_type"]);
    }

    /// <summary>
    /// A malformed model response fails the submission on the first attempt: it is not
    /// redelivered and not dead-lettered. (The report's Table 9 says "rejected and redelivered".)
    /// </summary>
    [NatsFact]
    public async Task MalformedModelResponse_FailsImmediatelyWithoutRedelivery()
    {
        await StartWorkerAsync((_, _) => Task.FromResult(Completion("this is not json")));
        var task = NewTask();

        await PublishTaskAsync(task);
        var result = await NextResultAsync();

        Assert.Equal("error", result.Data!.Status);
        Assert.Null(result.Data.FeedbackMarkdown);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal(1, _completionCalls);
        Assert.Equal(0, await CountAsync(Messaging.LlmTasksDlqStream));

        var failed = _logger.Find("pipeline.stage.failed", task.SubmissionId);
        Assert.NotNull(failed);
        Assert.Equal("llm", failed!["stage"]);
    }

    /// <summary>
    /// A provider timeout fails the submission on the first attempt (no retry). The report's
    /// R-7 target lists timeouts among failures handled "via bounded retries".
    /// </summary>
    [NatsFact]
    public async Task ProviderTimeout_FailsImmediatelyWithoutRetry()
    {
        await StartWorkerAsync(
            async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            httpTimeout: TimeSpan.FromMilliseconds(300));
        var task = NewTask();

        await PublishTaskAsync(task);
        var result = await NextResultAsync();

        Assert.Equal("error", result.Data!.Status);
        await Task.Delay(TimeSpan.FromSeconds(3));
        Assert.Equal(1, _completionCalls);
        Assert.Equal(0, await CountAsync(Messaging.LlmTasksDlqStream));
    }

    /// <summary>
    /// An undeserialisable task is acknowledged and a dead-letter entry is written, but the
    /// worker re-publishes the (null) deserialised object rather than the original bytes, so
    /// the dead-letter entry is empty and the bad payload cannot be inspected afterwards.
    /// </summary>
    [NatsFact]
    public async Task InvalidPayload_IsDeadLetteredButOriginalPayloadIsLost()
    {
        await StartWorkerAsync((_, _) => Task.FromResult(Completion("""{"feedback":"unused","taskSolved":null}""")));

        var ack = await _js.PublishAsync(Messaging.LlmLocalTaskSubject, Encoding.UTF8.GetBytes("{not valid json"));
        ack.EnsureSuccess();

        await WaitUntilAsync(async () => await CountAsync(Messaging.LlmTasksDlqStream) == 1, "invalid payload in the dead-letter stream");
        await WaitUntilAsync(async () => await CountAsync(Messaging.LlmTasksStream) == 0, "invalid payload to be acknowledged");
        Assert.Equal(0, _completionCalls);

        var deadLettered = await FirstDeadLetterAsync();
        Assert.Empty(deadLettered);
    }

    [NatsFact]
    public async Task DuplicateTaskDelivery_ProducesOneStoredResult()
    {
        await StartWorkerAsync((_, _) => Task.FromResult(Completion("""{"feedback":"Same answer","taskSolved":null}""")));
        var task = NewTask();

        await PublishTaskAsync(task);
        await PublishTaskAsync(task);

        await WaitUntilAsync(() => Task.FromResult(Volatile.Read(ref _completionCalls) == 2), "both deliveries to be processed");
        await WaitUntilAsync(async () => await CountAsync(Messaging.LlmTasksStream) == 0, "both tasks to be acknowledged");
        await Task.Delay(TimeSpan.FromSeconds(1));

        Assert.Equal(1, await CountAsync(Messaging.LlmResultsStream));
        var result = await NextResultAsync();
        Assert.Equal(task.SubmissionId, result.Data!.SubmissionId);
    }

    // -------------------------------------------------------------------------------- helpers

    private delegate Task<HttpResponseMessage> Responder(int callNumber, CancellationToken cancellationToken);

    private sealed class CountingHandler(LlmWorkerNatsTests owner, Responder responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref owner._completionCalls);
            return responder(call, cancellationToken);
        }
    }

    private sealed class FakeHttpClientFactory(HttpMessageHandler handler, TimeSpan? timeout) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://fake-llm.local") };
            if (timeout is { } value)
            {
                client.Timeout = value;
            }

            return client;
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<Dictionary<string, object?>> _entries = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var fields = new Dictionary<string, object?>();
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs)
                {
                    fields[key] = value;
                }
            }

            _entries.Enqueue(fields);
        }

        public Dictionary<string, object?>? Find(string eventName, Guid submissionId) =>
            _entries.LastOrDefault(fields =>
                fields.TryGetValue("event_name", out var name) && Equals(name, eventName) &&
                fields.TryGetValue("submission_id", out var id) && Equals(id, submissionId));
    }

    private async Task StartWorkerAsync(Responder responder, TimeSpan? httpTimeout = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalLlm:ModelName"] = "test-model",
                ["LocalLlm:MaxConcurrent"] = "1",
            })
            .Build();
        var handler = new CountingHandler(this, responder);
        var processor = new LlmTaskProcessor(configuration, new FakeHttpClientFactory(handler, httpTimeout));

        _workerConnection = new NatsConnection(new NatsOpts { Url = _url, SerializerRegistry = NatsJsonSerializerRegistry.Default });
        _worker = new Worker(_logger, _workerConnection, new NatsJSContext(_workerConnection), processor, configuration);
        await _worker.StartAsync(CancellationToken.None);

        await WaitUntilAsync(async () =>
        {
            try
            {
                await _js.GetConsumerAsync(Messaging.LlmTasksStream, Messaging.LlmLocalTaskConsumer);
                return true;
            }
            catch (NatsJSApiException)
            {
                return false;
            }
        }, "worker consumer to be created");
    }

    private static LlmTask NewTask() =>
        new(
            Guid.NewGuid(),
            "local",
            "system prompt",
            "user prompt",
            new LlmInferenceParameters(0.2, 100, 1.0),
            TraceParent: $"00-{Guid.NewGuid():N}-{Guid.NewGuid():N}"[..55] + "-01",
            EvaluationMode: "submit",
            SandboxFailed: false);

    private static string TraceId(LlmTask task) => task.TraceParent!.Split('-')[1];

    private static HttpResponseMessage Completion(string content) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                choices = new[] { new { finish_reason = "stop", message = new { content } } },
                usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
            })
        };

    private async Task PublishTaskAsync(LlmTask task)
    {
        var ack = await _js.PublishAsync(Messaging.LlmLocalTaskSubject, task, serializer: NatsJsonSerializer<LlmTask>.Default);
        ack.EnsureSuccess();
    }

    private async Task<INatsJSMsg<LlmResult>> NextResultAsync()
    {
        var consumer = await _js.CreateOrUpdateConsumerAsync(Messaging.LlmResultsStream, new ConsumerConfig("tests-llm-results"));
        var deadline = DateTime.UtcNow + ResultTimeout;
        while (DateTime.UtcNow < deadline)
        {
            var message = await consumer.NextAsync(
                serializer: NatsJsonSerializer<LlmResult>.Default,
                opts: new NatsJSNextOpts { Expires = TimeSpan.FromSeconds(5) });
            if (message is { } received)
            {
                await received.AckAsync();
                return received;
            }
        }

        throw new TimeoutException($"No LLM result within {ResultTimeout.TotalSeconds:0} s.");
    }

    private async Task<byte[]> FirstDeadLetterAsync()
    {
        var consumer = await _js.CreateOrUpdateConsumerAsync(Messaging.LlmTasksDlqStream, new ConsumerConfig("tests-llm-dlq"));
        var message = await consumer.NextAsync<byte[]>(opts: new NatsJSNextOpts { Expires = TimeSpan.FromSeconds(5) });
        Assert.NotNull(message);
        return message!.Data ?? [];
    }

    private async Task<long> CountAsync(string stream)
    {
        var info = await _js.GetStreamAsync(stream);
        return info.Info.State.Messages;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
    {
        var deadline = DateTime.UtcNow + ResultTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"Timed out waiting for {what}.");
    }
}
