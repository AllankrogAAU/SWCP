using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.ClientModel;
using System.ClientModel.Primitives;
using Azure;
using Azure.AI.OpenAI;
using llmWorker.Services;
using Microsoft.Extensions.Configuration;
using SWCP.Contracts;
using Xunit;

namespace SWCP.Tests.Unit;

public sealed class LlmTaskProcessorTests
{
    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class ResponseHttpClientFactory : IHttpClientFactory
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public ResponseHttpClientFactory(string responseBody)
            : this((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, responseBody)))
        {
        }

        public ResponseHttpClientFactory(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) =>
            _responder = responder;

        private sealed class ResponseHandler(
            Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                responder(request, cancellationToken);
        }

        public HttpClient CreateClient(string name) => new(new ResponseHandler(_responder))
        {
            BaseAddress = new Uri("http://localhost")
        };
    }

    [Fact]
    public async Task CompleteAsync_UnsupportedBackend_ThrowsInvalidOperationException()
    {
        var config = new ConfigurationBuilder().Build();
        var processor = new LlmTaskProcessor(config, new StubHttpClientFactory());
        var task = new LlmTask(
            Guid.NewGuid(),
            "unsupported_backend",
            "system prompt",
            "user prompt",
            new LlmInferenceParameters(0.2, 100, 1.0));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            processor.CompleteAsync(task, CancellationToken.None));

        Assert.Contains("Unsupported LLM backend 'unsupported_backend'", ex.Message);
    }

    [Fact]
    public async Task CompleteAsync_Local_ParsesFeedbackAndTaskSolved()
    {
        const string responseBody = """
            {
              "choices": [{
                "finish_reason": "stop",
                "message": { "content": "{\"feedback\":\"ok\",\"taskSolved\":null}" }
              }],
              "usage": { "prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2 }
            }
            """;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalLlm:ModelName"] = "test-model"
            })
            .Build();
        var processor = new LlmTaskProcessor(config, new ResponseHttpClientFactory(responseBody));
        var task = new LlmTask(
            Guid.NewGuid(),
            "local",
            "system prompt",
            "user prompt",
            new LlmInferenceParameters(0.2, 100, 1.0));

        var completion = await processor.CompleteAsync(task, CancellationToken.None);

        Assert.Equal("ok", completion.FeedbackMarkdown);
        Assert.Null(completion.TaskSolved);
        Assert.Equal("local", completion.BackendUsed);
    }

    /// <summary>
    /// Verifies the local request carries the selected model, system/user prompts, and the same
    /// strict structured-output fields expected by the common completion parser.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_Local_SendsStructuredProviderContract()
    {
        string? requestBody = null;
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory(async (request, cancellationToken) =>
            {
                requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
                return JsonResponse(
                    HttpStatusCode.OK,
                    LocalCompletionEnvelope("{\"feedback\":\"Local feedback\",\"taskSolved\":null}"));
            }));

        await processor.CompleteAsync(TestTask("local"), CancellationToken.None);

        using var requestDocument = JsonDocument.Parse(requestBody!);
        var request = requestDocument.RootElement;
        Assert.Equal("test-model", request.GetProperty("model").GetString());
        var messages = request.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("system prompt", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("user prompt", messages[1].GetProperty("content").GetString());
        Assert.Equal("json_schema", request.GetProperty("response_format").GetProperty("type").GetString());
        var requiredFields = request.GetProperty("response_format")
            .GetProperty("json_schema")
            .GetProperty("schema")
            .GetProperty("required")
            .EnumerateArray()
            .Select(field => field.GetString() ?? string.Empty)
            .ToArray();
        Assert.Equal(new[] { "feedback", "taskSolved" }, requiredFields);
    }

    [Fact]
    public void RetryableLlmException_PreservesInnerExceptionAndDelay()
    {
        var inner = new HttpRequestException("429 Too Many Requests");
        var retryDelay = TimeSpan.FromSeconds(5);

        var ex = new RetryableLlmException(retryDelay, inner);

        Assert.Equal(retryDelay, ex.RetryDelay);
        Assert.Same(inner, ex.InnerException);
        Assert.Contains("429", ex.Message);
    }

    private sealed class RoutingStubHandler(
        Func<string, HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request.RequestUri?.Host ?? string.Empty, request));
    }

    private sealed class NamedHttpClientFactory(
        Func<string, HttpRequestMessage, HttpResponseMessage> responder) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var client = new HttpClient(new RoutingStubHandler(responder))
            {
                BaseAddress = new Uri(name == "LocalLlmOverflow" ? "http://overflow.local:8080" : "http://primary.local:8080")
            };
            return client;
        }
    }

    private static HttpResponseMessage JsonCompletionResponse(string feedback) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                choices = new[]
                {
                    new
                    {
                        finish_reason = "stop",
                        message = new { content = $$"""{"feedback":"{{feedback}}","taskSolved":true}""" }
                    }
                },
                usage = new { prompt_tokens = 10, completion_tokens = 5, total_tokens = 15 }
            })
        };

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string body)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private static string LocalCompletionEnvelope(string content) =>
        JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    finish_reason = "stop",
                    message = new { content }
                }
            }
        });

    private static IConfiguration LocalConfiguration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalLlm:ModelName"] = "test-model"
            })
            .Build();

    private static LlmTask TestTask(string backend, string evaluationMode = "submit") =>
        new(
            Guid.NewGuid(),
            backend,
            "system prompt",
            "user prompt",
            new LlmInferenceParameters(0.2, 100, 1.0),
            EvaluationMode: evaluationMode);

    private static IConfiguration AzureConfiguration() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAIFoundry:DefaultModel"] = "TestModel",
                ["AzureAIFoundry:Models:TestModel:Endpoint"] = "https://azure.test",
                ["AzureAIFoundry:Models:TestModel:ApiKey"] = "test-key",
                ["AzureAIFoundry:Models:TestModel:Deployment"] = "test-deployment"
            })
            .Build();

    private static AzureOpenAIClient FakeAzureClient(
        Uri endpoint,
        AzureKeyCredential credential,
        HttpMessageHandler handler)
    {
        var options = new AzureOpenAIClientOptions
        {
            Transport = new HttpClientPipelineTransport(new HttpClient(handler)),
            RetryPolicy = new ClientRetryPolicy(0)
        };
        return new AzureOpenAIClient(endpoint, credential, options);
    }

    [Fact]
    public async Task CompleteAsync_LocalRouting_ReportsPrimaryOverflowAndFallbackTargets()
    {
        var metricsLoad = 0;
        var overflowStatus = HttpStatusCode.OK;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalLlm:ModelName"] = "test-model",
                ["LocalLlm:OverflowBaseUrl"] = "http://overflow.local:8080",
                ["LocalLlm:PrimaryMaxConcurrent"] = "4"
            })
            .Build();

        var factory = new NamedHttpClientFactory((host, req) =>
        {
            if (req.RequestUri?.AbsolutePath == "/metrics")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"vllm:num_requests_running {metricsLoad}\nvllm:num_requests_waiting 0\n")
                };
            }

            if (host == "overflow.local" && overflowStatus != HttpStatusCode.OK)
            {
                return new HttpResponseMessage(overflowStatus);
            }

            return JsonCompletionResponse(host == "overflow.local" ? "from-overflow" : "from-primary");
        });

        var processor = new LlmTaskProcessor(config, factory);
        var task = new LlmTask(
            Guid.NewGuid(),
            "local",
            "system",
            "user",
            new LlmInferenceParameters(0.2, 100, 1.0),
            EvaluationMode: "submit");

        var primaryResult = await processor.CompleteAsync(task, CancellationToken.None);
        Assert.Equal("primary", primaryResult.Target);
        Assert.Equal("from-primary", primaryResult.FeedbackMarkdown);

        // Wait past metrics cache (200ms) then simulate saturated primary
        await Task.Delay(250);
        metricsLoad = 4;
        var overflowResult = await processor.CompleteAsync(task, CancellationToken.None);
        Assert.Equal("overflow", overflowResult.Target);
        Assert.Equal("from-overflow", overflowResult.FeedbackMarkdown);

        overflowStatus = HttpStatusCode.ServiceUnavailable;
        var fallbackResult = await processor.CompleteAsync(task, CancellationToken.None);
        Assert.Equal("overflow_fallback", fallbackResult.Target);
        Assert.Equal("from-primary", fallbackResult.FeedbackMarkdown);
    }

    [Fact]
    public async Task CompleteAsync_AzureMockEnabled_ReturnsPayloadAndLognormalBounds()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAIFoundry:MockEnabled"] = "true",
                ["AzureAIFoundry:MockLogMean"] = "0.6931",
                ["AzureAIFoundry:MockLogStdDev"] = "0.25",
                ["AzureAIFoundry:MockMinMs"] = "1",
                ["AzureAIFoundry:MockMaxMs"] = "5"
            })
            .Build();
        var processor = new LlmTaskProcessor(config, new StubHttpClientFactory());

        var submitTask = new LlmTask(
            Guid.NewGuid(),
            "azure",
            "system prompt",
            "user prompt",
            new LlmInferenceParameters(0.2, 100, 1.0),
            EvaluationMode: "submit",
            SandboxFailed: false);

        var submitResult = await processor.CompleteAsync(submitTask, CancellationToken.None);
        Assert.Equal("azure", submitResult.BackendUsed);
        Assert.Equal("azure", submitResult.Target);
        Assert.True(submitResult.TaskSolved);
        Assert.False(string.IsNullOrWhiteSpace(submitResult.FeedbackMarkdown));
        Assert.NotNull(submitResult.TokenUsage);
        Assert.True(submitResult.TokenUsage!.CompletionTokens > 0);

        var hintTask = submitTask with { EvaluationMode = "hint" };
        var hintResult = await processor.CompleteAsync(hintTask, CancellationToken.None);
        Assert.Null(hintResult.TaskSolved);
    }

    /// <summary>
    /// Ensures a provider envelope that is not valid JSON or lacks a usable choice/message/content
    /// is rejected as a protocol error instead of being converted into user-facing feedback.
    /// </summary>
    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"choices\":[]}")]
    [InlineData("{\"choices\":[{}]}")]
    [InlineData("{\"choices\":[{\"message\":{}}]}")]
    [InlineData("{\"choices\":[{\"message\":{\"content\":42}}]}")]
    public async Task CompleteAsync_LocalMalformedProviderEnvelope_ThrowsJsonException(string responseBody)
    {
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory(responseBody));

        var exception = await Assert.ThrowsAnyAsync<JsonException>(() =>
            processor.CompleteAsync(TestTask("local"), CancellationToken.None));
        Assert.NotEmpty(exception.Message);
    }

    /// <summary>
    /// Ensures malformed, incomplete, wrongly typed, or empty structured completion data is not
    /// accepted as a successful completion. The taskSolved field is nullable, but must be present
    /// and boolean-or-null; feedback must be a non-empty string.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{\"taskSolved\":null}")]
    [InlineData("{\"feedback\":\"feedback\"}")]
    [InlineData("{\"feedback\":42,\"taskSolved\":null}")]
    [InlineData("{\"feedback\":\"\",\"taskSolved\":null}")]
    [InlineData("{\"feedback\":\"   \",\"taskSolved\":null}")]
    [InlineData("{\"feedback\":\"feedback\",\"taskSolved\":\"true\"}")]
    public async Task CompleteAsync_LocalMalformedCompletion_ThrowsJsonException(string completionContent)
    {
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory(LocalCompletionEnvelope(completionContent)));

        var exception = await Assert.ThrowsAnyAsync<JsonException>(() =>
            processor.CompleteAsync(TestTask("local"), CancellationToken.None));
        Assert.NotEmpty(exception.Message);
    }

    /// <summary>
    /// Verifies local-provider throttling preserves Retry-After so the worker can delay redelivery
    /// instead of immediately retrying and worsening a rate limit.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_LocalRateLimited_UsesRetryAfterDelay()
    {
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory((_, _) =>
            {
                var response = JsonResponse(HttpStatusCode.TooManyRequests, "{\"error\":\"busy\"}");
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7));
                return Task.FromResult(response);
            }));

        var exception = await Assert.ThrowsAsync<RetryableLlmException>(() =>
            processor.CompleteAsync(TestTask("local"), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(7), exception.RetryDelay);
        Assert.IsType<HttpRequestException>(exception.InnerException);
    }

    /// <summary>
    /// Verifies a local-provider server failure is classified as transient and receives the
    /// configured retry delay, while permanent client errors remain immediate failures.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_LocalTransientHttpError_IsRetryable()
    {
        const HttpStatusCode statusCode = HttpStatusCode.ServiceUnavailable;
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory((_, _) =>
                Task.FromResult(JsonResponse(statusCode, "{\"error\":\"busy\"}"))));

        var exception = await Assert.ThrowsAsync<RetryableLlmException>(() =>
            processor.CompleteAsync(TestTask("local"), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(5), exception.RetryDelay);
        Assert.Contains(((int)statusCode).ToString(), exception.InnerException!.Message);
    }

    /// <summary>
    /// Verifies an HTTP 408 provider timeout follows the transient retry path rather than being
    /// treated as a permanent client error.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_LocalRequestTimeout_IsRetryable()
    {
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory((_, _) =>
                Task.FromResult(JsonResponse(HttpStatusCode.RequestTimeout, "{\"error\":\"timeout\"}"))));

        var exception = await Assert.ThrowsAsync<RetryableLlmException>(() =>
            processor.CompleteAsync(TestTask("local"), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(5), exception.RetryDelay);
        Assert.Contains("408", exception.InnerException!.Message);
    }

    /// <summary>
    /// Verifies a non-retryable local-provider client error is surfaced rather than retried.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_LocalBadRequest_IsNotRetryable()
    {
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory((_, _) =>
                Task.FromResult(JsonResponse(HttpStatusCode.BadRequest, "{\"error\":\"invalid request\"}"))));

        var exception = await Assert.ThrowsAsync<HttpRequestException>(() =>
            processor.CompleteAsync(TestTask("local"), CancellationToken.None));

        Assert.Equal(HttpStatusCode.BadRequest, exception.StatusCode);
    }

    /// <summary>
    /// Verifies a dropped connection is treated as transient so the worker can retry instead of
    /// immediately publishing an unrecoverable submission failure.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_LocalConnectionFailure_IsRetryable()
    {
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory((_, _) =>
                Task.FromException<HttpResponseMessage>(new HttpRequestException("connection dropped"))));

        var exception = await Assert.ThrowsAsync<RetryableLlmException>(() =>
            processor.CompleteAsync(TestTask("local"), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(5), exception.RetryDelay);
        Assert.IsType<HttpRequestException>(exception.InnerException);
    }

    /// <summary>
    /// Verifies an HTTP timeout is retryable, but cancellation requested by the worker is not
    /// converted into a provider retry.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_LocalProviderTimeout_IsRetryable()
    {
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory((_, _) =>
                Task.FromException<HttpResponseMessage>(new TaskCanceledException("provider timeout"))));

        var exception = await Assert.ThrowsAsync<RetryableLlmException>(() =>
            processor.CompleteAsync(TestTask("local"), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(5), exception.RetryDelay);
        Assert.IsType<TaskCanceledException>(exception.InnerException);
    }

    /// <summary>
    /// Ensures a cancellation requested by worker shutdown propagates as cancellation instead of
    /// being reclassified as a provider timeout and scheduled for another delivery.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_LocalWorkerCancellation_IsNotRetryable()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var processor = new LlmTaskProcessor(
            LocalConfiguration(),
            new ResponseHttpClientFactory((_, token) =>
                Task.FromCanceled<HttpResponseMessage>(token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            processor.CompleteAsync(TestTask("local"), cancellation.Token));
    }

    /// <summary>
    /// Verifies the Azure-compatible provider's successful structured response maps to the same
    /// completion contract as local inference, including backend identity and token usage.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_AzureProvider_ParsesCompletionContract()
    {
        const string responseBody = """
            {
              "id": "chatcmpl-test",
              "object": "chat.completion",
              "created": 1730000000,
              "model": "test-model",
              "choices": [{
                "index": 0,
                "finish_reason": "stop",
                "message": {
                  "role": "assistant",
                  "content": "{\"feedback\":\"Azure feedback\",\"taskSolved\":true}"
                }
              }],
              "usage": {
                "prompt_tokens": 4,
                "completion_tokens": 3,
                "total_tokens": 7
              }
            }
            """;
        string? requestBody = null;
        Uri? requestUri = null;
        var handler = new AzureResponseHandler(async (request, cancellationToken) =>
        {
            requestUri = request.RequestUri;
            requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return JsonResponse(HttpStatusCode.OK, responseBody);
        });
        var processor = new LlmTaskProcessor(
            AzureConfiguration(),
            new StubHttpClientFactory(),
            (endpoint, credential) => FakeAzureClient(endpoint, credential, handler));

        var completion = await processor.CompleteAsync(TestTask("azure"), CancellationToken.None);

        Assert.Equal("Azure feedback", completion.FeedbackMarkdown);
        Assert.True(completion.TaskSolved);
        Assert.Equal("azure", completion.BackendUsed);
        Assert.Equal("azure", completion.Target);
        Assert.Equal(new LlmTokenUsage(4, 3, 7), completion.TokenUsage);
        using var requestDocument = JsonDocument.Parse(requestBody!);
        var request = requestDocument.RootElement;
        Assert.Contains("test-deployment", requestUri!.AbsolutePath);
        var messages = request.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("system prompt", messages[0].GetProperty("content").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("user prompt", messages[1].GetProperty("content").GetString());
        Assert.Equal("json_schema", request.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Contains("feedback", request.GetRawText());
        Assert.Contains("taskSolved", request.GetRawText());
    }

    /// <summary>
    /// Verifies malformed structured content from Azure is rejected by the same parser as local
    /// output, rather than being returned as a successful LLM completion.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_AzureMalformedCompletion_ThrowsJsonException()
    {
        const string responseBody = """
            {
              "id": "chatcmpl-test",
              "object": "chat.completion",
              "created": 1730000000,
              "model": "test-model",
              "choices": [{
                "index": 0,
                "finish_reason": "stop",
                "message": { "role": "assistant", "content": "not-json" }
              }]
            }
            """;
        var handler = new AzureResponseHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, responseBody)));
        var processor = new LlmTaskProcessor(
            AzureConfiguration(),
            new StubHttpClientFactory(),
            (endpoint, credential) => FakeAzureClient(endpoint, credential, handler));

        await Assert.ThrowsAnyAsync<JsonException>(() =>
            processor.CompleteAsync(TestTask("azure"), CancellationToken.None));
    }

    private static string AzureMalformedEnvelope(string scenario) =>
        scenario switch
        {
            "invalid-json" => "{",
            "missing-choices" => """
                {
                  "id": "chatcmpl-test",
                  "object": "chat.completion",
                  "created": 1730000000,
                  "model": "test-model"
                }
                """,
            "empty-choices" => """
                {
                  "id": "chatcmpl-test",
                  "object": "chat.completion",
                  "created": 1730000000,
                  "model": "test-model",
                  "choices": []
                }
                """,
            "missing-message" => """
                {
                  "id": "chatcmpl-test",
                  "object": "chat.completion",
                  "created": 1730000000,
                  "model": "test-model",
                  "choices": [{ "index": 0, "finish_reason": "stop" }]
                }
                """,
            "missing-content" => """
                {
                  "id": "chatcmpl-test",
                  "object": "chat.completion",
                  "created": 1730000000,
                  "model": "test-model",
                  "choices": [{
                    "index": 0,
                    "finish_reason": "stop",
                    "message": { "role": "assistant" }
                  }]
                }
                """,
            "empty-content" => """
                {
                  "id": "chatcmpl-test",
                  "object": "chat.completion",
                  "created": 1730000000,
                  "model": "test-model",
                  "choices": [{
                    "index": 0,
                    "finish_reason": "stop",
                    "message": { "role": "assistant", "content": "" }
                  }]
                }
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

    /// <summary>
    /// Verifies malformed Azure transport envelopes are rejected for invalid JSON and missing or
    /// empty choice/message/content fields, not just for invalid JSON inside a valid message.
    /// </summary>
    [Theory]
    [InlineData("invalid-json")]
    [InlineData("missing-choices")]
    [InlineData("empty-choices")]
    [InlineData("missing-message")]
    [InlineData("missing-content")]
    [InlineData("empty-content")]
    public async Task CompleteAsync_AzureMalformedProviderEnvelope_Throws(string scenario)
    {
        var handler = new AzureResponseHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.OK, AzureMalformedEnvelope(scenario))));
        var processor = new LlmTaskProcessor(
            AzureConfiguration(),
            new StubHttpClientFactory(),
            (endpoint, credential) => FakeAzureClient(endpoint, credential, handler));

        await Assert.ThrowsAnyAsync<JsonException>(() =>
            processor.CompleteAsync(TestTask("azure"), CancellationToken.None));
    }

    /// <summary>
    /// Verifies Azure throttling and server failures are classified as retryable with the
    /// configured provider-specific delays.
    /// </summary>
    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 30)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 5)]
    [InlineData(HttpStatusCode.RequestTimeout, 5)]
    public async Task CompleteAsync_AzureTransientHttpError_IsRetryable(
        HttpStatusCode statusCode,
        int retryDelaySeconds)
    {
        var handler = new AzureResponseHandler((_, _) =>
            Task.FromResult(JsonResponse(statusCode, "{\"error\":{\"message\":\"provider unavailable\"}}")));
        var processor = new LlmTaskProcessor(
            AzureConfiguration(),
            new StubHttpClientFactory(),
            (endpoint, credential) => FakeAzureClient(endpoint, credential, handler));

        var exception = await Assert.ThrowsAsync<RetryableLlmException>(() =>
            processor.CompleteAsync(TestTask("azure"), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(retryDelaySeconds), exception.RetryDelay);
        Assert.IsType<ClientResultException>(exception.InnerException);
    }

    /// <summary>
    /// Verifies an unrecoverable Azure client error remains a terminal provider error rather than
    /// entering the retry path.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_AzureUnauthorized_IsNotRetryable()
    {
        var handler = new AzureResponseHandler((_, _) =>
            Task.FromResult(JsonResponse(HttpStatusCode.Unauthorized, "{\"error\":{\"message\":\"unauthorized\"}}")));
        var processor = new LlmTaskProcessor(
            AzureConfiguration(),
            new StubHttpClientFactory(),
            (endpoint, credential) => FakeAzureClient(endpoint, credential, handler));

        var exception = await Assert.ThrowsAsync<ClientResultException>(() =>
            processor.CompleteAsync(TestTask("azure"), CancellationToken.None));

        Assert.Equal((int)HttpStatusCode.Unauthorized, exception.Status);
    }

    /// <summary>
    /// Verifies an Azure network failure is treated as transient, matching the local-provider
    /// policy and allowing JetStream redelivery instead of returning a premature terminal error.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_AzureConnectionFailure_IsRetryable()
    {
        var handler = new AzureResponseHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("connection dropped")));
        var processor = new LlmTaskProcessor(
            AzureConfiguration(),
            new StubHttpClientFactory(),
            (endpoint, credential) => FakeAzureClient(endpoint, credential, handler));

        var exception = await Assert.ThrowsAsync<RetryableLlmException>(() =>
            processor.CompleteAsync(TestTask("azure"), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(5), exception.RetryDelay);
        Assert.NotNull(exception.InnerException);
    }

    /// <summary>
    /// Verifies that a timeout from an Azure-compatible provider is retryable unless the worker's
    /// own cancellation token caused it.
    /// </summary>
    [Fact]
    public async Task CompleteAsync_AzureProviderTimeout_IsRetryable()
    {
        var handler = new AzureResponseHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("provider timeout")));
        var processor = new LlmTaskProcessor(
            AzureConfiguration(),
            new StubHttpClientFactory(),
            (endpoint, credential) => FakeAzureClient(endpoint, credential, handler));

        var exception = await Assert.ThrowsAsync<RetryableLlmException>(() =>
            processor.CompleteAsync(TestTask("azure"), CancellationToken.None));

        Assert.Equal(TimeSpan.FromSeconds(5), exception.RetryDelay);
    }

    private sealed class AzureResponseHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            responder(request, cancellationToken);
    }

    [Fact]
    public void ComputeAzureMockDelayMs_DefaultLognormal_ProducesBoundedVariableDelays()
    {
        var config = new ConfigurationBuilder().Build();
        var samples = Enumerable.Range(0, 200)
            .Select(_ => LlmTaskProcessor.ComputeAzureMockDelayMs(config))
            .ToArray();

        Assert.All(samples, ms => Assert.InRange(ms, 1400, 6000));
        Assert.True(samples.Distinct().Count() > 20);
        var mean = samples.Average();
        Assert.InRange(mean, 2000, 3200);
    }
}

