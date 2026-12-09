using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using llmWorker.Services;
using Microsoft.Extensions.Configuration;
using SWCP.Contracts;

namespace SWCP.Tests.Unit;

/// <summary>
/// Provider error handling, malformed responses and task-contract checks for
/// <see cref="LlmTaskProcessor"/>. All tests use fake HTTP handlers: no model, broker,
/// credentials or network access are required.
///
/// Retry/NAK/dead-letter behaviour after the processor throws lives in llmWorker.Worker and
/// is not covered here (it needs a real NATS JetStream server).
/// </summary>
public sealed class LlmProviderErrorTests
{
    private delegate Task<HttpResponseMessage> Responder(HttpRequestMessage request, CancellationToken cancellationToken);

    private sealed class DelegateHandler(Responder responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    private sealed class FakeHttpClientFactory(Responder responder, TimeSpan? timeout = null) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new DelegateHandler(responder))
            {
                BaseAddress = new Uri(name == "LocalLlmOverflow" ? "http://overflow.local:8080" : "http://primary.local:8080")
            };
            if (timeout is { } value)
            {
                client.Timeout = value;
            }

            return client;
        }
    }

    private static IConfiguration LocalConfig(params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?> { ["LocalLlm:ModelName"] = "test-model" };
        foreach (var (key, value) in extra)
        {
            values[key] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static LlmTask LocalTask(string evaluationMode = "submit", bool sandboxFailed = false) =>
        new(
            Guid.NewGuid(),
            "local",
            "system prompt",
            "user prompt",
            new LlmInferenceParameters(0.2, 100, 1.0),
            TraceParent: null,
            EvaluationMode: evaluationMode,
            SandboxFailed: sandboxFailed);

    private static LlmTaskProcessor LocalProcessor(Responder responder, IConfiguration? config = null, TimeSpan? timeout = null) =>
        new(config ?? LocalConfig(), new FakeHttpClientFactory(responder, timeout));

    private static Responder Respond(Func<HttpResponseMessage> factory) => (_, _) => Task.FromResult(factory());

    private static HttpResponseMessage RawBody(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>Wraps model output <paramref name="content"/> in an OpenAI-compatible chat completion body.</summary>
    private static HttpResponseMessage Completion(string? content, string finishReason = "stop", bool includeUsage = true)
    {
        var body = new Dictionary<string, object?>
        {
            ["choices"] = new[]
            {
                new Dictionary<string, object?>
                {
                    ["finish_reason"] = finishReason,
                    ["message"] = new Dictionary<string, object?> { ["content"] = content }
                }
            }
        };
        if (includeUsage)
        {
            body["usage"] = new { prompt_tokens = 11, completion_tokens = 7, total_tokens = 18 };
        }

        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    // ---------------------------------------------------------------------------------
    // Transient provider errors -> RetryableLlmException (Worker NAKs with RetryDelay)
    // ---------------------------------------------------------------------------------

    [Fact]
    public async Task Local_429WithRetryAfter_ThrowsRetryableWithProviderDelay()
    {
        var processor = LocalProcessor(Respond(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
            return response;
        }));

        var ex = await Assert.ThrowsAsync<RetryableLlmException>(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(7), ex.RetryDelay);
        Assert.IsType<HttpRequestException>(ex.InnerException);
    }

    [Fact]
    public async Task Local_429WithoutRetryAfter_ThrowsRetryableWithDefaultTenSecondDelay()
    {
        var processor = LocalProcessor(Respond(() => new HttpResponseMessage(HttpStatusCode.TooManyRequests)));

        var ex = await Assert.ThrowsAsync<RetryableLlmException>(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(10), ex.RetryDelay);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.GatewayTimeout)]
    public async Task Local_5xx_ThrowsRetryableWithFiveSecondDelay(HttpStatusCode status)
    {
        var processor = LocalProcessor(Respond(() => new HttpResponseMessage(status)));

        var ex = await Assert.ThrowsAsync<RetryableLlmException>(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(5), ex.RetryDelay);
        Assert.Contains(((int)status).ToString(), ex.Message);
    }

    // ---------------------------------------------------------------------------------
    // Unrecoverable provider errors -> non-retryable exception (Worker publishes an error result)
    // ---------------------------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task Local_4xxOtherThan429_ThrowsNonRetryableHttpRequestException(HttpStatusCode status)
    {
        var processor = LocalProcessor(Respond(() => RawBody("""{"error":"bad"}""", status)));

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.Equal(status, ex.StatusCode);
    }

    [Fact]
    public async Task Local_ConnectionFailure_ThrowsNonRetryableHttpRequestException()
    {
        var processor = LocalProcessor((_, _) => throw new HttpRequestException("Connection refused"));

        var ex = await Record.ExceptionAsync(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.IsType<HttpRequestException>(ex);
    }

    /// <summary>
    /// a provider timeout is not classified as retryable. HttpClient's
    /// timeout surfaces as TaskCanceledException, which the Worker treats as a terminal
    /// failure (error result, no NAK/redelivery). This test pins current behaviour.
    /// </summary>
    [Fact]
    public async Task Local_ProviderTimeout_IsNotRetryable_AndIsNotReportedAsCallerCancellation()
    {
        var processor = LocalProcessor(
            async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            },
            timeout: TimeSpan.FromMilliseconds(100));
        using var callerToken = new CancellationTokenSource();

        var ex = await Record.ExceptionAsync(() => processor.CompleteAsync(LocalTask(), callerToken.Token));

        var canceled = Assert.IsType<TaskCanceledException>(ex);
        Assert.IsType<TimeoutException>(canceled.InnerException);
        Assert.False(callerToken.IsCancellationRequested);
    }

    [Fact]
    public async Task Local_CallerCancellation_PropagatesOperationCanceled()
    {
        var processor = LocalProcessor(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var callerToken = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processor.CompleteAsync(LocalTask(), callerToken.Token));
    }

    // ---------------------------------------------------------------------------------
    // Malformed responses must fail, never produce success-shaped feedback
    // ---------------------------------------------------------------------------------

    public static TheoryData<string, string> MalformedEnvelopes => new()
    {
        { "body is not JSON", "<html>502 from proxy</html>" },
        { "empty body", "" },
        { "missing choices", """{"id":"x"}""" },
        { "empty choices array", """{"choices":[]}""" },
        { "choice without message", """{"choices":[{"finish_reason":"stop"}]}""" },
        { "message without content", """{"choices":[{"finish_reason":"stop","message":{"role":"assistant"}}]}""" },
        { "usage missing token fields", """{"choices":[{"finish_reason":"stop","message":{"content":"{\"feedback\":\"x\",\"taskSolved\":null}"}}],"usage":{}}""" },
    };

    [Theory]
    [MemberData(nameof(MalformedEnvelopes))]
    public async Task Local_MalformedProviderEnvelope_ThrowsNonRetryable(string caseName, string body)
    {
        var processor = LocalProcessor(Respond(() => RawBody(body)));

        var ex = await Record.ExceptionAsync(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.True(ex is not null, $"Expected '{caseName}' to fail, but a completion was returned.");
        Assert.IsNotType<RetryableLlmException>(ex);
    }

    public static TheoryData<string, string?> MalformedModelContent => new()
    {
        { "null content", null },
        { "empty content", "" },
        { "plain text instead of JSON", "Your loop is off by one." },
        { "JSON array", """["feedback"]""" },
        { "missing taskSolved", """{"feedback":"ok"}""" },
        { "missing feedback", """{"taskSolved":true}""" },
        { "feedback is a number", """{"feedback":42,"taskSolved":true}""" },
        { "feedback is null", """{"feedback":null,"taskSolved":true}""" },
        { "taskSolved is a string", """{"feedback":"ok","taskSolved":"yes"}""" },
        { "taskSolved is a number", """{"feedback":"ok","taskSolved":1}""" },
    };

    [Theory]
    [MemberData(nameof(MalformedModelContent))]
    public async Task Local_MalformedModelContent_ThrowsJsonException(string caseName, string? content)
    {
        var processor = LocalProcessor(Respond(() => Completion(content)));

        var ex = await Record.ExceptionAsync(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.True(ex is JsonException, $"Expected JsonException for '{caseName}', got {ex?.GetType().Name ?? "a completion"}.");
    }

    [Fact]
    public async Task Local_MissingUsage_ReturnsCompletionWithoutTokenUsage()
    {
        var processor = LocalProcessor(Respond(() => Completion("""{"feedback":"ok","taskSolved":true}""", includeUsage: false)));

        var completion = await processor.CompleteAsync(LocalTask(), CancellationToken.None);

        Assert.Equal("ok", completion.FeedbackMarkdown);
        Assert.Null(completion.TokenUsage);
    }

    /// <summary>
    /// when the model stops on the token limit and returns broken JSON, the
    /// processor recovers the partial feedback and returns a completion (success-shaped) marked
    /// "[response truncated for length]" with no task-solved judgment. This pins current behaviour
    /// so the group can decide whether it is the intended policy.
    /// </summary>
    [Fact]
    public async Task Local_TruncatedJsonOnLengthFinish_ReturnsRecoveredFeedbackWithoutJudgment()
    {
        var processor = LocalProcessor(Respond(() =>
            Completion("""{"feedback":"Check the loop bound in main, it reads past the end of""", finishReason: "length")));

        var completion = await processor.CompleteAsync(LocalTask("submit"), CancellationToken.None);

        Assert.StartsWith("Check the loop bound in main", completion.FeedbackMarkdown);
        Assert.EndsWith("[response truncated for length]", completion.FeedbackMarkdown);
        Assert.Null(completion.TaskSolved);
    }

    [Fact]
    public async Task Local_ValidJsonOnLengthFinish_IsParsedNormally()
    {
        var processor = LocalProcessor(Respond(() =>
            Completion("""{"feedback":"complete","taskSolved":true}""", finishReason: "length")));

        var completion = await processor.CompleteAsync(LocalTask("submit"), CancellationToken.None);

        Assert.Equal("complete", completion.FeedbackMarkdown);
        Assert.True(completion.TaskSolved);
    }

    // ---------------------------------------------------------------------------------
    // Task-solved judgment is only retained for successful submit evaluations
    // ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("submit", false, true, true)]
    [InlineData("submit", false, false, false)]
    [InlineData("submit", true, true, null)]
    [InlineData("hint", false, true, null)]
    [InlineData("hint", true, false, null)]
    public async Task Local_TaskSolvedJudgment_RetainedOnlyForSubmitWithoutSandboxFailure(
        string evaluationMode, bool sandboxFailed, bool modelSays, bool? expected)
    {
        var modelJson = $$"""{"feedback":"ok","taskSolved":{{(modelSays ? "true" : "false")}}}""";
        var processor = LocalProcessor(Respond(() => Completion(modelJson)));

        var completion = await processor.CompleteAsync(LocalTask(evaluationMode, sandboxFailed), CancellationToken.None);

        Assert.Equal(expected, completion.TaskSolved);
    }

    // ---------------------------------------------------------------------------------
    // Configuration errors fail explicitly
    // ---------------------------------------------------------------------------------

    [Fact]
    public async Task Local_MissingModelName_ThrowsInvalidOperationBeforeCallingProvider()
    {
        var called = false;
        var processor = new LlmTaskProcessor(
            new ConfigurationBuilder().Build(),
            new FakeHttpClientFactory((_, _) =>
            {
                called = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            }));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.Contains("model name", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(called);
    }

    [Fact]
    public async Task Azure_MissingEndpointConfiguration_ThrowsInvalidOperation()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAIFoundry:DefaultModel"] = "TestModel",
                ["AzureAIFoundry:Models:TestModel:Endpoint"] = "",
                ["AzureAIFoundry:Models:TestModel:ApiKey"] = "",
                ["AzureAIFoundry:Models:TestModel:Deployment"] = "test-deployment"
            })
            .Build();
        var processor = new LlmTaskProcessor(config, new FakeHttpClientFactory(Respond(() => new HttpResponseMessage(HttpStatusCode.OK))));
        var task = LocalTask() with { Backend = "azure" };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => processor.CompleteAsync(task, CancellationToken.None));

        Assert.Contains("Endpoint, ApiKey, and Deployment", ex.Message);
    }

    // ---------------------------------------------------------------------------------
    // Overflow routing under provider errors
    // ---------------------------------------------------------------------------------

    private static IConfiguration OverflowConfig() => LocalConfig(
        ("LocalLlm:OverflowBaseUrl", "http://overflow.local:8080"),
        ("LocalLlm:PrimaryMaxConcurrent", "1"));

    /// <summary>Primary reports saturation via /metrics so the processor chooses the overflow node.</summary>
    private static Responder SaturatedPrimary(Func<HttpRequestMessage, HttpResponseMessage> completions) => (request, _) =>
        Task.FromResult(request.RequestUri!.AbsolutePath == "/metrics"
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("vllm:num_requests_running 1\n") }
            : completions(request));

    [Fact]
    public async Task LocalOverflow_UnreachableOverflowNode_FallsBackToPrimary()
    {
        var processor = LocalProcessor(
            SaturatedPrimary(request => request.RequestUri!.Host == "overflow.local"
                ? throw new HttpRequestException("Connection refused")
                : Completion("""{"feedback":"from-primary","taskSolved":null}""")),
            OverflowConfig());

        var completion = await processor.CompleteAsync(LocalTask(), CancellationToken.None);

        Assert.Equal("overflow_fallback", completion.Target);
        Assert.Equal("from-primary", completion.FeedbackMarkdown);
    }

    [Fact]
    public async Task LocalOverflow_OverflowThrottles_IsRetryableAndDoesNotFallBack()
    {
        var primaryCompletionCalls = 0;
        var processor = LocalProcessor(
            SaturatedPrimary(request =>
            {
                if (request.RequestUri!.Host == "overflow.local")
                {
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                }

                primaryCompletionCalls++;
                return Completion("""{"feedback":"from-primary","taskSolved":null}""");
            }),
            OverflowConfig());

        await Assert.ThrowsAsync<RetryableLlmException>(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.Equal(0, primaryCompletionCalls);
    }

    [Fact]
    public async Task LocalOverflow_BothNodesUnavailable_ThrowsRetryable()
    {
        var processor = LocalProcessor(
            SaturatedPrimary(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            OverflowConfig());

        var ex = await Assert.ThrowsAsync<RetryableLlmException>(() => processor.CompleteAsync(LocalTask(), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(5), ex.RetryDelay);
    }

    [Fact]
    public async Task LocalRouting_MetricsEndpointDown_UsesPrimary()
    {
        var processor = LocalProcessor(
            (request, _) => request.RequestUri!.AbsolutePath == "/metrics"
                ? throw new HttpRequestException("metrics unavailable")
                : Task.FromResult(Completion("""{"feedback":"ok","taskSolved":null}""")),
            OverflowConfig());

        var completion = await processor.CompleteAsync(LocalTask(), CancellationToken.None);

        Assert.Equal("primary", completion.Target);
    }

    // ---------------------------------------------------------------------------------
    // Request contract sent to the local (OpenAI-compatible) provider
    // ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("submit", 1500)]
    [InlineData("hint", 300)]
    public async Task Local_RequestPayload_MatchesOpenAiCompatibleContract(string evaluationMode, int expectedFeedbackMaxLength)
    {
        string? capturedPath = null;
        JsonDocument? captured = null;
        var processor = LocalProcessor(async (request, cancellationToken) =>
        {
            capturedPath = request.RequestUri!.AbsolutePath;
            captured = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return Completion("""{"feedback":"ok","taskSolved":null}""");
        });
        var task = new LlmTask(
            Guid.NewGuid(), "local", "the system prompt", "the user prompt",
            new LlmInferenceParameters(0.3, 256, 0.9), EvaluationMode: evaluationMode);

        await processor.CompleteAsync(task, CancellationToken.None);

        Assert.Equal("/v1/chat/completions", capturedPath);
        using var document = captured!;
        var root = document.RootElement;
        Assert.Equal("test-model", root.GetProperty("model").GetString());
        Assert.Equal(256, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal(0.3, root.GetProperty("temperature").GetDouble());
        Assert.Equal(0.9, root.GetProperty("top_p").GetDouble());

        var messages = root.GetProperty("messages");
        Assert.Equal(2, messages.GetArrayLength());
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("the system prompt", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("the user prompt", messages[1].GetProperty("content").GetString());

        var format = root.GetProperty("response_format");
        Assert.Equal("json_schema", format.GetProperty("type").GetString());
        var schema = format.GetProperty("json_schema").GetProperty("schema");
        Assert.Equal(
            expectedFeedbackMaxLength,
            schema.GetProperty("properties").GetProperty("feedback").GetProperty("maxLength").GetInt32());
        var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.Equal(["feedback", "taskSolved"], required);
    }

    [Fact]
    public async Task LocalAndAzureMock_ReturnEquivalentCompletionShape()
    {
        var localProcessor = LocalProcessor(Respond(() => Completion("""{"feedback":"local feedback","taskSolved":true}""")));
        var azureProcessor = new LlmTaskProcessor(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["AzureAIFoundry:MockEnabled"] = "true",
                    ["AzureAIFoundry:MockMinMs"] = "0",
                    ["AzureAIFoundry:MockMaxMs"] = "0"
                })
                .Build(),
            new FakeHttpClientFactory(Respond(() => throw new InvalidOperationException("Azure mock must not call HTTP"))));
        var submit = LocalTask("submit");

        var local = await localProcessor.CompleteAsync(submit, CancellationToken.None);
        var azure = await azureProcessor.CompleteAsync(submit with { Backend = "azure" }, CancellationToken.None);

        foreach (var (completion, backend) in new[] { (local, "local"), (azure, "azure") })
        {
            Assert.Equal(backend, completion.BackendUsed);
            Assert.False(string.IsNullOrWhiteSpace(completion.FeedbackMarkdown));
            Assert.NotNull(completion.TokenUsage);
            Assert.Equal(
                completion.TokenUsage!.PromptTokens + completion.TokenUsage.CompletionTokens,
                completion.TokenUsage.TotalTokens);
            Assert.True(completion.TaskSolved);
        }
    }
}
