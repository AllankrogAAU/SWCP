using System.Net.Http.Json;
using System.Text.Json;

namespace coreApi.Services;

public interface ISubmissionRouter
{
    Task<string> RouteAsync(string category, string sourceCode, CancellationToken cancellationToken);
}

public sealed class DebertaSubmissionRouter(HttpClient httpClient) : ISubmissionRouter
{
    public async Task<string> RouteAsync(
        string category,
        string sourceCode,
        CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            "/route",
            new RouteRequest(category, sourceCode),
            cancellationToken);
        response.EnsureSuccessStatusCode();

        RouteResponse? route;
        try
        {
            route = await response.Content.ReadFromJsonAsync<RouteResponse>(
                cancellationToken: cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The DeBERTa router returned invalid JSON.", exception);
        }

        return route?.Route switch
        {
            "azure" => "azure",
            "local" => "local",
            null => throw new InvalidDataException("The DeBERTa router returned an empty response."),
            var value => throw new InvalidDataException(
                $"The DeBERTa router returned unsupported route '{value}'.")
        };
    }

    private sealed record RouteRequest(string Category, string SourceCode);
    private sealed record RouteResponse(string? Route);
}
