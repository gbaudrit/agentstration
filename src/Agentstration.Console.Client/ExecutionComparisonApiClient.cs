using System.Net.Http.Json;
using Agentstration.Api.Contracts;

namespace Agentstration.Web.Console;

public interface IExecutionComparisonApiClient
{
    Task<ExecutionComparison> CompareAsync(ExecutionComparisonRequest request, CancellationToken token);
    Task<ExecutionLinkPage> QueryLinksAsync(ExecutionLinkQuery query, CancellationToken token);
}

public sealed class ExecutionComparisonApiClient(HttpClient httpClient) : IExecutionComparisonApiClient
{
    public Task<ExecutionComparison> CompareAsync(ExecutionComparisonRequest request, CancellationToken token) =>
        PostAsync<ExecutionComparisonRequest, ExecutionComparison>("api/execution-comparisons/query", request, request.Runs[0]?.ScopeRef, token);

    public Task<ExecutionLinkPage> QueryLinksAsync(ExecutionLinkQuery query, CancellationToken token) =>
        PostAsync<ExecutionLinkQuery, ExecutionLinkPage>("api/execution-comparisons/links/query", query, query.Run.ScopeRef, token);

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest request, string? scope, CancellationToken token)
        where TResponse : class
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.TryAddWithoutValidation(ConsoleContextHeaders.Name, scope);
        using var response = await httpClient.SendAsync(message, token);
        await ApiResponse.EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<TResponse>(token)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty comparison.", Guid.NewGuid().ToString("N"));
    }
}
