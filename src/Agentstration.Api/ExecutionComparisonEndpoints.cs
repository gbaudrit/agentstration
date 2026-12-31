using System.Text.Json;
using Agentstration.Api.Contracts;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using HttpJsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Agentstration.Web;

internal static class ExecutionComparisonEndpoints
{
    private const int MaxBodyBytes = 8192;

    public static void MapExecutionComparisonApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/api/execution-comparisons/query", QueryAsync<ExecutionComparisonRequest>)
            .WithName("QueryExecutionComparison")
            .WithSummary("Compare two to eight terminal Agent Runs or Flow Runs in selection order")
            .Accepts<ExecutionComparisonRequest>("application/json")
            .Produces<ExecutionComparison>()
            .WithComparisonDefaults();
        endpoints.MapPost("/api/execution-comparisons/links/query", QueryAsync<ExecutionLinkQuery>)
            .WithName("QueryExecutionLinks")
            .WithSummary("Filter and page verified execution links for one terminal Agent Run or Flow Run")
            .Accepts<ExecutionLinkQuery>("application/json")
            .Produces<ExecutionLinkPage>()
            .WithComparisonDefaults();
    }

    private static RouteHandlerBuilder WithComparisonDefaults(this RouteHandlerBuilder builder) =>
        builder.RequireAuthorization(AgentstrationPolicies.CanReadRuns)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status415UnsupportedMediaType);

    private static async Task<IResult> QueryAsync<T>(HttpRequest request, HttpResponse response,
        [FromQuery(Name = "api-version")] string? apiVersion, ExecutionComparisonService service, IOptions<HttpJsonOptions> json,
        CancellationToken token) where T : class
    {
        response.Headers.CacheControl = "no-store";
        if (apiVersion is not null && apiVersion != ResourceApiVersions.CoreV1)
            return Problem(StatusCodes.Status400BadRequest, "api_version_not_supported");
        if (request.ContentLength > MaxBodyBytes)
            return Problem(StatusCodes.Status413PayloadTooLarge, "comparison_body_too_large");

        var buffer = new byte[MaxBodyBytes + 1];
        var bytesRead = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token);
        if (bytesRead > MaxBodyBytes) return Problem(StatusCodes.Status413PayloadTooLarge, "comparison_body_too_large");

        T? query;
        try { query = JsonSerializer.Deserialize<T>(buffer.AsSpan(0, bytesRead), json.Value.SerializerOptions); }
        catch (JsonException) { return Problem(StatusCodes.Status400BadRequest, "invalid_comparison_body"); }
        if (query is null) return Problem(StatusCodes.Status400BadRequest, "invalid_comparison_body");

        if (query is ExecutionLinkQuery links)
        {
            var page = await service.QueryLinksAsync(links, token);
            return Respond(page.Value, page.Error);
        }
        if (query is not ExecutionComparisonRequest selection) return Problem(StatusCodes.Status400BadRequest, "invalid_comparison_body");
        var result = await service.CompareAsync(selection, token);
        return Respond(result.Value, result.Error);
    }

    private static IResult Respond<T>(T? value, ExecutionComparisonError? error) =>
        error switch
        {
            ExecutionComparisonError.InvalidSelection => Problem(StatusCodes.Status400BadRequest, "invalid_comparison_selection"),
            ExecutionComparisonError.DuplicateReference => Problem(StatusCodes.Status400BadRequest, "duplicate_execution_reference"),
            ExecutionComparisonError.RunNotFound => Problem(StatusCodes.Status404NotFound, "execution_not_found"),
            ExecutionComparisonError.RunNotTerminal => Problem(StatusCodes.Status409Conflict, "execution_not_terminal"),
            _ => Results.Ok(value)
        };

    private static IResult Problem(int status, string code) => Results.Problem(statusCode: status, title: code);
}
