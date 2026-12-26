using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Web.Components.Models;
using Agentstration.Work;
using Agentstration.Work.Contracts;

namespace Agentstration.Web.Console;

internal static class ApiResponse
{
    public static async Task<T> ReadAsync<T>(HttpClient client, string path, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(path, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        return await response.Content.ReadFromJsonAsync<T>(cancellationToken) ?? throw new AgentstrationApiException("Agentstration API returned an empty response.", Guid.NewGuid().ToString("N"));
    }

    public static async Task<T> ReadAsync<T>(HttpClient client, string path, ResourceScopeRef contextScope, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Agentstration-Context", contextScope.Value);
        using var response = await client.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);

        return await response.Content.ReadFromJsonAsync<T>(cancellationToken) ?? throw new AgentstrationApiException("Agentstration API returned an empty response.", Guid.NewGuid().ToString("N"));
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        var correlationId = response.Headers.TryGetValues("X-Correlation-ID", out var values) ? values.FirstOrDefault() : null;
        ApiProblemDetails? problem = null;
        try { problem = await response.Content.ReadFromJsonAsync<ApiProblemDetails>(cancellationToken); }
        catch (HttpRequestException) { }
        catch (System.Text.Json.JsonException) { }
        var message = problem?.Detail ?? problem?.Title ?? $"Agentstration API returned {(int)response.StatusCode} ({response.ReasonPhrase}).";
        throw new AgentstrationApiException(message, correlationId ?? Guid.NewGuid().ToString("N"), response.StatusCode, problem?.Title)
        {
            ProblemType = problem?.Type,
            ProblemCode = problem?.Code,
            CompositionErrorCode = problem?.CompositionErrorCode,
            ValidationIssues = problem?.ValidationIssues?.Take(10).ToArray() ?? []
        };
    }

    private sealed record ApiProblemDetails(string? Title, string? Detail, int? Status, string? Type,
        IReadOnlyList<ApiValidationIssue>? ValidationIssues = null, string? CompositionErrorCode = null, string? Code = null);
}

public sealed record ApiValidationIssue(string Path, string Code, string? Keyword = null);

public sealed class AgentstrationApiException(string message, string errorId, HttpStatusCode? statusCode = null, string? problemTitle = null) : Exception(message)
{
    public string ErrorId { get; } = errorId;
    public HttpStatusCode? StatusCode { get; } = statusCode;
    public string? ProblemTitle { get; } = problemTitle;
    public string? ProblemCode { get; init; }
    public string? ProblemType { get; init; }
    public string? CompositionErrorCode { get; init; }
    public IReadOnlyList<ApiValidationIssue> ValidationIssues { get; init; } = [];
    public bool IsConcurrencyConflict => StatusCode == HttpStatusCode.PreconditionFailed
        || StatusCode == HttpStatusCode.Conflict && string.Equals(ProblemTitle, "Resource version conflict", StringComparison.OrdinalIgnoreCase);
}

