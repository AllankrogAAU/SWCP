using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Azure;
using Azure.AI.OpenAI;
using Azure.AI.OpenAI.Chat;
using Microsoft.Extensions.Http;
using OpenAI.Chat;
using System.ClientModel;
using SWCP.Contracts;

namespace llmWorker.Services;

public sealed record LlmCompletion(
    string FeedbackMarkdown,
    LlmTokenUsage? TokenUsage,
    bool? TaskSolved,
    string? Target = null,
    string? BackendUsed = null);

public sealed class RetryableLlmException(TimeSpan retryDelay, Exception innerException)
    : Exception(innerException.Message, innerException)
{
    public TimeSpan RetryDelay { get; } = retryDelay;
}

public sealed class LlmTaskProcessor(
    IConfiguration configuration,
    IHttpClientFactory httpClientFactory,
    Func<Uri, AzureKeyCredential, AzureOpenAIClient>? azureClientFactory = null)
{
    private const string StructuredResponseFormatName = "submission_feedback";
    private const string StructuredResponseSchema = """
                {
                    "type": "object",
                    "properties": {
                        "feedback": { "type": "string", "maxLength": 1500 },
                        "taskSolved": { "type": ["boolean", "null"] }
                    },
                    "required": ["feedback", "taskSolved"],
                    "additionalProperties": false
                }
                """;
    private const string HintStructuredResponseSchema = """
                {
                    "type": "object",
                    "properties": {
                        "feedback": { "type": "string", "maxLength": 300 },
                        "taskSolved": { "type": ["boolean", "null"] }
                    },
                    "required": ["feedback", "taskSolved"],
                    "additionalProperties": false
                }
                """;
    private const string PrimaryClientName = "LocalLlm";
    private const string OverflowClientName = "LocalLlmOverflow";
    private readonly Func<Uri, AzureKeyCredential, AzureOpenAIClient> _azureClientFactory =
        azureClientFactory ?? (static (endpoint, credential) => new AzureOpenAIClient(endpoint, credential));
    private readonly ConcurrentDictionary<string, (ChatClient Client, string Deployment)> _azureClients = new();
    private readonly string? _overflowBaseUrl = configuration["LocalLlm:OverflowBaseUrl"];
    private readonly SemaphoreSlim _metricsLock = new(1, 1);
    private long _metricsCacheExpiresTick;
    private int _cachedPrimaryLoad;
    private int _primaryActiveCount;

    public async Task<LlmCompletion> CompleteAsync(LlmTask task, CancellationToken cancellationToken) =>
        task.Backend switch
        {
            "azure" => (await CompleteAzureAsync(task, cancellationToken)) with { BackendUsed = "azure" },
            "local" => (await CompleteLocalAsync(task, cancellationToken)) with { BackendUsed = "local" },
            _ => throw new InvalidOperationException($"Unsupported LLM backend '{task.Backend}'.")
        };

    private async Task<LlmCompletion> CompleteAzureAsync(LlmTask task, CancellationToken cancellationToken)
    {
        if (configuration.GetValue<bool>("AzureAIFoundry:MockEnabled"))
        {
            var delayMs = ComputeAzureMockDelayMs(configuration);
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, cancellationToken);
            }

            var solved = task.EvaluationMode == "submit" && !task.SandboxFailed ? true : (bool?)null;
            const string mockFeedback =
                "Review the compiler and test diagnostics carefully to verify edge-case handling, loop bounds, and variable initialization. " +
                "Compare your actual output against the expected output step by step to locate the discrepancy and fix the underlying logic.";
            return new LlmCompletion(
                mockFeedback,
                new LlmTokenUsage(320, 65, 385),
                solved,
                "azure");
        }

        var modelKey = configuration["AzureAIFoundry:DefaultModel"] ?? "Gpt6Sol";
        var (client, deployment) = _azureClients.GetOrAdd(modelKey, key =>
        {
            var settings = configuration.GetSection($"AzureAIFoundry:Models:{key}");
            var endpoint = settings["Endpoint"];
            var apiKey = settings["ApiKey"];
            var configuredDeployment = settings["Deployment"];
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(configuredDeployment))
            {
                throw new InvalidOperationException(
                    $"Azure AI Foundry configuration for '{key}' must include Endpoint, ApiKey, and Deployment.");
            }

            var azureClient = _azureClientFactory(new Uri(endpoint), new AzureKeyCredential(apiKey));
            return (azureClient.GetChatClient(configuredDeployment), configuredDeployment);
        });

        var options = new ChatCompletionOptions
        {
            MaxOutputTokenCount = task.Parameters.MaxTokens,
            ResponseFormat = ChatResponseFormat.CreateJsonSchemaFormat(
                StructuredResponseFormatName,
                BinaryData.FromString(GetStructuredResponseSchema(task, constrainHintFeedback: false)),
                jsonSchemaIsStrict: true)
        };
#pragma warning disable AOAI001
        options.SetNewMaxCompletionTokensPropertyEnabled();
#pragma warning restore AOAI001
        ChatMessage[] messages =
        [
            new SystemChatMessage(task.SystemPrompt),
            new UserChatMessage(task.UserPrompt)
        ];

        try
        {
            var response = await client.CompleteChatAsync(messages, options, cancellationToken);
            var result = response.Value;
            var usage = result.Usage is null
                ? null
                : new LlmTokenUsage(result.Usage.InputTokenCount, result.Usage.OutputTokenCount, result.Usage.TotalTokenCount);
            string content;
            try
            {
                content = result.Content.Count > 0 ? result.Content[0].Text : string.Empty;
            }
            catch (Exception exception) when (
                exception is ArgumentOutOfRangeException or NullReferenceException)
            {
                throw new JsonException(
                    "Azure AI Foundry returned a malformed completion envelope.",
                    exception);
            }

            if (string.IsNullOrWhiteSpace(content))
            {
                throw new JsonException("Azure AI Foundry returned a missing or empty completion message.");
            }

            return ParseCompletion(content, usage, task, "azure");
        }
        catch (ClientResultException exception) when (exception.Status == (int)HttpStatusCode.TooManyRequests)
        {
            throw new RetryableLlmException(TimeSpan.FromSeconds(30), exception);
        }
        catch (ClientResultException exception) when (
            exception.Status == (int)HttpStatusCode.RequestTimeout ||
            exception.Status >= 500)
        {
            throw new RetryableLlmException(TimeSpan.FromSeconds(5), exception);
        }
        catch (ClientResultException exception) when (exception.Status == 0)
        {
            throw new RetryableLlmException(TimeSpan.FromSeconds(5), exception);
        }
        catch (HttpRequestException exception)
        {
            throw new RetryableLlmException(TimeSpan.FromSeconds(5), exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RetryableLlmException(TimeSpan.FromSeconds(5), exception);
        }
    }

    private async Task<LlmCompletion> CompleteLocalAsync(LlmTask task, CancellationToken cancellationToken)
    {
        if (configuration.GetValue<bool>("LocalLlm:MockEnabled"))
        {
            var delayMs = Math.Max(0, configuration.GetValue<int?>("LocalLlm:MockLatencyMs") ?? 5);
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, cancellationToken);
            }

            var solved = task.EvaluationMode == "submit" && !task.SandboxFailed ? true : (bool?)null;
            return new LlmCompletion(
                "Mock LLM feedback for infinite-GPU bottleneck benchmarking.",
                new LlmTokenUsage(250, 80, 330),
                solved,
                "mock");
        }

        var modelName = configuration["LocalLlm:ModelName"] ?? configuration["LLM_MODEL_NAME"];
        if (string.IsNullOrWhiteSpace(modelName))
        {
            throw new InvalidOperationException("Local LLM model name is not configured.");
        }

        var payload = new
        {
            model = modelName,
            messages = new[]
            {
                new { role = "system", content = task.SystemPrompt },
                new { role = "user", content = task.UserPrompt }
            },
            temperature = task.Parameters.Temperature,
            max_tokens = task.Parameters.MaxTokens,
            top_p = task.Parameters.TopP,
            presence_penalty = 0.3,
            frequency_penalty = 0.3,
            response_format = new
            {
                type = "json_schema",
                json_schema = new
                {
                    name = StructuredResponseFormatName,
                    schema = ParseStructuredResponseSchema(task)
                }
            }
        };

        var clientName = await SelectLocalClientNameAsync(cancellationToken);
        HttpResponseMessage response;
        string target;
        try
        {
            (response, target) = await SendLocalCompletionAsync(clientName, payload, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            throw new RetryableLlmException(TimeSpan.FromSeconds(5), exception);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RetryableLlmException(TimeSpan.FromSeconds(5), exception);
        }

        using (response)
        {
            if ((int)response.StatusCode == 429)
            {
                var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                throw new RetryableLlmException(delay, new HttpRequestException("Local LLM returned 429."));
            }

            if (response.StatusCode == HttpStatusCode.RequestTimeout ||
                (int)response.StatusCode >= 500)
            {
                throw new RetryableLlmException(TimeSpan.FromSeconds(5), new HttpRequestException($"Local LLM returned {(int)response.StatusCode}."));
            }

            response.EnsureSuccessStatusCode();
            using var document = await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException("Local LLM returned an empty response.");
            var root = document.RootElement;
            var content = GetLocalResponseContent(root, out var isLengthFinish);
            if (isLengthFinish)
            {
                content = RecoverTruncatedJson(content, task);
            }

            LlmTokenUsage? usage = null;
            if (root.TryGetProperty("usage", out var tokenUsage))
            {
                usage = new LlmTokenUsage(
                    tokenUsage.GetProperty("prompt_tokens").GetInt32(),
                    tokenUsage.GetProperty("completion_tokens").GetInt32(),
                    tokenUsage.GetProperty("total_tokens").GetInt32());
            }

            return ParseCompletion(content, usage, task, target);
        }
    }

    private static LlmCompletion ParseCompletion(
        string content,
        LlmTokenUsage? usage,
        LlmTask task,
        string? target = null)
    {
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("feedback", out var feedbackElement) ||
            feedbackElement.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(feedbackElement.GetString()) ||
            !root.TryGetProperty("taskSolved", out var taskSolvedElement) ||
            taskSolvedElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
        {
            throw new JsonException("The LLM response must contain non-empty string feedback and a boolean-or-null taskSolved field.");
        }

        bool? taskSolved = taskSolvedElement.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
        if (task.EvaluationMode != "submit" || task.SandboxFailed)
        {
            taskSolved = null;
        }

        return new LlmCompletion(
            feedbackElement.GetString()!,
            usage,
            taskSolved,
            target);
    }

    private static string GetLocalResponseContent(JsonElement root, out bool isLengthFinish)
    {
        isLengthFinish = false;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() == 0)
        {
            throw new JsonException("The local LLM response must contain at least one choice.");
        }

        var choice = choices[0];
        if (choice.ValueKind != JsonValueKind.Object ||
            !choice.TryGetProperty("message", out var message) ||
            message.ValueKind != JsonValueKind.Object ||
            !message.TryGetProperty("content", out var contentElement) ||
            contentElement.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("The local LLM response choice must contain string message content.");
        }

        if (choice.TryGetProperty("finish_reason", out var finishReason))
        {
            if (finishReason.ValueKind != JsonValueKind.String)
            {
                throw new JsonException("The local LLM response finish_reason must be a string.");
            }

            isLengthFinish = finishReason.GetString() == "length";
        }

        return contentElement.GetString() ?? string.Empty;
    }

    private static string RecoverTruncatedJson(string content, LlmTask task)
    {
        try
        {
            using var testDoc = JsonDocument.Parse(content);
            return content;
        }
        catch (JsonException)
        {
            var feedback = content;
            var keyIdx = content.IndexOf("\"feedback\":", StringComparison.OrdinalIgnoreCase);
            if (keyIdx >= 0)
            {
                var valStart = content.IndexOf('\"', keyIdx + 11);
                if (valStart >= 0)
                {
                    feedback = content[(valStart + 1)..];
                }
            }
            feedback = feedback.TrimEnd('\\', '\"', ',', ' ', '\r', '\n', '\t') + "... [response truncated for length]";
            return JsonSerializer.Serialize(new
            {
                feedback,
                taskSolved = (bool?)null
            });
        }
    }

    private static string GetStructuredResponseSchema(LlmTask task, bool constrainHintFeedback) =>
        constrainHintFeedback && task.EvaluationMode == "hint"
            ? HintStructuredResponseSchema
            : StructuredResponseSchema;

    private static JsonElement ParseStructuredResponseSchema(LlmTask task)
    {
        using var document = JsonDocument.Parse(GetStructuredResponseSchema(task, constrainHintFeedback: true));
        return document.RootElement.Clone();
    }

    private async Task<string> SelectLocalClientNameAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_overflowBaseUrl))
        {
            return PrimaryClientName;
        }

        var primaryThreshold = Math.Max(1,
            configuration.GetValue<int?>("LocalLlm:PrimaryMaxConcurrent")
            ?? configuration.GetValue<int?>("LocalLlm:MaxConcurrent")
            ?? configuration.GetValue<int?>("VLLM_MAX_NUM_SEQS")
            ?? 4);

        var localPrimary = Volatile.Read(ref _primaryActiveCount);
        if (localPrimary >= primaryThreshold)
        {
            return OverflowClientName;
        }

        var primaryLoad = Math.Max(localPrimary, await GetPrimaryQueueLoadAsync(cancellationToken));
        return primaryLoad >= primaryThreshold ? OverflowClientName : PrimaryClientName;
    }

    private async Task<(HttpResponseMessage Response, string Target)> SendLocalCompletionAsync(
        string clientName,
        object payload,
        CancellationToken cancellationToken)
    {
        var fellBackFromOverflow = false;
        if (clientName == OverflowClientName)
        {
            try
            {
                var overflowResponse = await httpClientFactory.CreateClient(OverflowClientName)
                    .PostAsJsonAsync("/v1/chat/completions", payload, cancellationToken);
                if (overflowResponse.StatusCode != HttpStatusCode.ServiceUnavailable &&
                    overflowResponse.StatusCode != HttpStatusCode.BadGateway)
                {
                    return (overflowResponse, "overflow");
                }

                overflowResponse.Dispose();
                fellBackFromOverflow = true;
            }
            catch (HttpRequestException)
            {
                // Overflow node is unreachable or starting up; fall back to primary vLLM.
                fellBackFromOverflow = true;
            }
        }

        Interlocked.Increment(ref _primaryActiveCount);
        try
        {
            var response = await httpClientFactory.CreateClient(PrimaryClientName)
                .PostAsJsonAsync("/v1/chat/completions", payload, cancellationToken);
            return (response, fellBackFromOverflow ? "overflow_fallback" : "primary");
        }
        finally
        {
            Interlocked.Decrement(ref _primaryActiveCount);
        }
    }

    private async Task<int> GetPrimaryQueueLoadAsync(CancellationToken cancellationToken)
    {
        var now = Environment.TickCount64;
        if (now < Volatile.Read(ref _metricsCacheExpiresTick))
        {
            return Volatile.Read(ref _cachedPrimaryLoad);
        }

        await _metricsLock.WaitAsync(cancellationToken);
        try
        {
            now = Environment.TickCount64;
            if (now < _metricsCacheExpiresTick)
            {
                return _cachedPrimaryLoad;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(400));

            var metricsText = await httpClientFactory.CreateClient(PrimaryClientName)
                .GetStringAsync("/metrics", timeoutCts.Token);
            _cachedPrimaryLoad = ParseVllmLoadFromMetrics(metricsText);
            _metricsCacheExpiresTick = Environment.TickCount64 + 200;
            return _cachedPrimaryLoad;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return Volatile.Read(ref _primaryActiveCount);
        }
        finally
        {
            _metricsLock.Release();
        }
    }

    private static int ParseVllmLoadFromMetrics(string metricsText)
    {
        double total = 0;
        using var reader = new StringReader(metricsText);
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            if (!line.StartsWith("vllm:num_requests_running", StringComparison.Ordinal) &&
                !line.StartsWith("vllm:num_requests_waiting", StringComparison.Ordinal))
            {
                continue;
            }

            var lastSpace = line.LastIndexOf(' ');
            if (lastSpace >= 0 &&
                double.TryParse(line.AsSpan(lastSpace + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                total += value;
            }
        }

        return (int)Math.Ceiling(total);
    }

    public static int ComputeAzureMockDelayMs(IConfiguration configuration)
    {
        // Fitted to 620 valid GPT-6-sol Azure API calls (log-mean=7.8001 -> ~2441 ms, sigma=0.2603, observed range 1434..5974 ms).
        var logMean = configuration.GetValue<double?>("AzureAIFoundry:MockLogMean") ?? 7.8001;
        var logStdDev = Math.Max(0.0, configuration.GetValue<double?>("AzureAIFoundry:MockLogStdDev") ?? 0.2603);
        var minMs = Math.Max(0, configuration.GetValue<int?>("AzureAIFoundry:MockMinMs") ?? 1400);
        var maxMs = Math.Max(minMs, configuration.GetValue<int?>("AzureAIFoundry:MockMaxMs") ?? 6000);

        double sample;
        if (logStdDev <= 0.0)
        {
            sample = Math.Exp(logMean);
        }
        else
        {
            var u1 = 1.0 - Random.Shared.NextDouble();
            var u2 = 1.0 - Random.Shared.NextDouble();
            var z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
            sample = Math.Exp(logMean + logStdDev * z);
        }

        if (!double.IsFinite(sample))
        {
            return maxMs;
        }

        var rounded = (int)Math.Round(sample);
        return Math.Clamp(rounded, minMs, maxMs);
    }
}