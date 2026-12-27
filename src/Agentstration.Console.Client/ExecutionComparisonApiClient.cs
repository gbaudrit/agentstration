using System.Net.Http.Json;
using Agentstration.Api.Contracts;

namespace Agentstration.Web.Console;

public interface IExecutionComparisonApiClient
{
    Task<ExecutionComparison> CompareAsync(ExecutionComparisonRequest request, CancellationToken token);
}

public sealed class ExecutionComparisonApiClient(HttpClient httpClient) : IExecutionComparisonApiClient
{
    public async Task<ExecutionComparison> CompareAsync(ExecutionComparisonRequest request, CancellationToken token)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "api/execution-comparisons/query")
        {
            Content = JsonContent.Create(request)
        };
        message.Headers.TryAddWithoutValidation(ConsoleContextHeaders.Name, request.Runs[0]?.ScopeRef);
        using var response = await httpClient.SendAsync(message, token);
        await ApiResponse.EnsureSuccessAsync(response, token);
        return await response.Content.ReadFromJsonAsync<ExecutionComparison>(token)
            ?? throw new AgentstrationApiException("Agentstration API returned an empty comparison.", Guid.NewGuid().ToString("N"));
    }
}
