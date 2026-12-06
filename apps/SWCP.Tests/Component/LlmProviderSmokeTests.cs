using llmWorker.Services;
using Microsoft.Extensions.Configuration;
using SWCP.Contracts;
using Xunit.Abstractions;

namespace SWCP.Tests.Component;

public sealed class LlmProviderSmokeFactAttribute : FactAttribute
{
    public LlmProviderSmokeFactAttribute()
    {
        if (!string.Equals(
                Environment.GetEnvironmentVariable("LLM_PROVIDER_SMOKE"),
                "1",
                StringComparison.Ordinal))
        {
            Skip = "Set LLM_PROVIDER_SMOKE=1 to run live provider smoke tests.";
        }
    }
}

[Trait("Category", "ProviderSmoke")]
public sealed class LlmProviderSmokeTests(ITestOutputHelper output)
{
    private sealed class ConfiguredHttpClientFactory(Uri baseAddress) : IHttpClientFactory, IDisposable
    {
        private readonly HttpClient _client = new()
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromMinutes(5)
        };

        public HttpClient CreateClient(string name) => _client;

        public void Dispose() => _client.Dispose();
    }

    private static LlmTask CreateSmokeTask(string backend) =>
        new(
            Guid.NewGuid(),
            backend,
            "Give concise, actionable feedback for a test submission.",
            "Explain why checking an array boundary matters in one short sentence.",
            new LlmInferenceParameters(0.0, 128, 1.0),
            EvaluationMode: "hint");

    /// <summary>
    /// Sends one credential-free-from-output request directly to local vLLM. This detects endpoint,
    /// model-name, connectivity, and OpenAI-compatible structured-response problems while avoiding
    /// brittle assertions about the exact generated wording.
    /// </summary>
    [LlmProviderSmokeFact]
    public async Task CompleteAsync_LocalProvider_ReturnsHintContract()
    {
        var modelName = Environment.GetEnvironmentVariable("LocalLlm__ModelName")
            ?? Environment.GetEnvironmentVariable("LLM_MODEL_NAME");
        if (string.IsNullOrWhiteSpace(modelName))
        {
            throw new InvalidOperationException(
                "Set LocalLlm__ModelName or LLM_MODEL_NAME before running provider smoke tests.");
        }

        var baseAddress = Environment.GetEnvironmentVariable("LocalLlm__BaseUrl")
            ?? Environment.GetEnvironmentVariable("LOCAL_LLM_BASE_URL")
            ?? $"http://localhost:{Environment.GetEnvironmentVariable("LOCAL_LLM_PORT") ?? "8080"}";
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalLlm:ModelName"] = modelName
            })
            .Build();
        using var httpClientFactory = new ConfiguredHttpClientFactory(new Uri(baseAddress));
        var processor = new LlmTaskProcessor(configuration, httpClientFactory);

        var completion = await processor.CompleteAsync(CreateSmokeTask("local"), CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(completion.FeedbackMarkdown));
        Assert.Null(completion.TaskSolved);
        Assert.Equal("local", completion.BackendUsed);
        output.WriteLine($"Provider smoke passed: backend=local model={modelName}");
    }

    /// <summary>
    /// Sends one request directly to the configured Azure deployment. It verifies the provider's
    /// structured-output contract and records the backend/deployment without logging endpoint or
    /// credential values.
    /// </summary>
    [LlmProviderSmokeFact]
    public async Task CompleteAsync_AzureProvider_ReturnsHintContract()
    {
        var modelKey = Environment.GetEnvironmentVariable("AzureAIFoundry__DefaultModel") ?? "Gpt6Sol";
        var prefix = $"AzureAIFoundry__Models__{modelKey}__";
        var endpoint = Environment.GetEnvironmentVariable(prefix + "Endpoint");
        var apiKey = Environment.GetEnvironmentVariable(prefix + "ApiKey");
        var deployment = Environment.GetEnvironmentVariable(prefix + "Deployment");
        if (string.IsNullOrWhiteSpace(endpoint) ||
            string.IsNullOrWhiteSpace(apiKey) ||
            string.IsNullOrWhiteSpace(deployment))
        {
            throw new InvalidOperationException(
                $"Set {prefix}Endpoint, {prefix}ApiKey, and {prefix}Deployment before running provider smoke tests.");
        }

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAIFoundry:DefaultModel"] = modelKey,
                [$"AzureAIFoundry:Models:{modelKey}:Endpoint"] = endpoint,
                [$"AzureAIFoundry:Models:{modelKey}:ApiKey"] = apiKey,
                [$"AzureAIFoundry:Models:{modelKey}:Deployment"] = deployment
            })
            .Build();
        using var httpClientFactory = new ConfiguredHttpClientFactory(new Uri("http://localhost"));
        var processor = new LlmTaskProcessor(configuration, httpClientFactory);

        var completion = await processor.CompleteAsync(CreateSmokeTask("azure"), CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(completion.FeedbackMarkdown));
        Assert.Null(completion.TaskSolved);
        Assert.Equal("azure", completion.BackendUsed);
        output.WriteLine($"Provider smoke passed: backend=azure deployment={deployment}");
    }
}
