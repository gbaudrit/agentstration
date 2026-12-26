using Agentstration.Api.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Security;
using Microsoft.AspNetCore.Mvc;

namespace Agentstration.Knowledge.Api.Internal;

internal static class KnowledgeProjectionEndpoints
{
    private const string ProblemBase = "https://agentstration.dev/problems/";

    public static void Map(RouteGroupBuilder definitions, IEndpointRouteBuilder endpoints)
    {
        definitions.MapPost("/{name}/runs", StartAsync)
            .Produces<KnowledgeProjectionResource>(StatusCodes.Status202Accepted)
            .WithSummary("Start a Projection run against exact inputs")
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        definitions.MapGet("/{name}/runs", ListAsync)
            .Produces<IEnumerable<KnowledgeProjectionResource>>()
            .WithSummary("List Projection runs")
            .RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        endpoints.MapGet("/api/projection-runs/{id}", GetAsync).Produces<KnowledgeProjectionResource>()
            .WithSummary("Read the state and provenance of a Projection run").RequireAuthorization(AgentstrationPolicies.CanReadRuns);
    }

    private static Task<IResult> StartAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        StartKnowledgeProjectionRequest body,
        HttpResponse response,
        KnowledgeProjectionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var stored = await service.AdmitAsync(new(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef)), body, cancellationToken);
            response.Headers.Location = Location(stored.Value);
            response.Headers.ETag = stored.ETag;
            return Results.Json(stored.Value with { TransformationInputAccess = null }, statusCode: StatusCodes.Status202Accepted);
        });

    private static Task<IResult> ListAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        KnowledgeProjectionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () => Results.Ok(
            (await service.ListAsync(new(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef)), cancellationToken))
                .Select(run => run with { TransformationInputAccess = null })));

    private static Task<IResult> GetAsync(
        string id,
        string? @namespace,
        HttpResponse response,
        KnowledgeProjectionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var stored = await service.GetAsync(id, ResourceNamespace.Parse(@namespace), cancellationToken);
            response.Headers.ETag = stored.ETag;
            return Results.Ok(stored.Value with { TransformationInputAccess = null });
        });

    private static string Location(KnowledgeProjectionResource value) =>
        $"/api/projection-runs/{Uri.EscapeDataString(value.Name)}?namespace={Uri.EscapeDataString(value.Namespace.Value)}";

    internal static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (KnowledgeProjectionException exception)
        {
            var status = exception.Code switch
            {
                "knowledge_projection_not_found" or "knowledge_projection_source_not_found" or "projection_definition_not_found"
                    or "knowledge_definition_not_found" or "knowledge_binding_unavailable" or "knowledge_instance_not_found" => 404,
                "knowledge_projection_activation_conflict" or "knowledge_projection_idempotency_conflict"
                    or "knowledge_instance_conflict" or "knowledge_instance_adoption_required" => 409,
                "knowledge_projection_capacity" => 429,
                "knowledge_projection_publication_pending" => 503,
                "projection_access_denied" or "knowledge_version_unavailable" or "knowledge_target_denied" => 403,
                _ => 422
            };
            return Problem(exception.Code, "Invalid Knowledge projection", status, exception.Message);
        }
        catch (KnowledgeSourceValidationException exception) { return Problem(exception.Code, "Invalid Projection definition", 422, exception.Message); }
        catch (Agentstration.Stores.StoreException exception)
        { return Problem(exception.Code, "Invalid Store binding", exception.Status, exception.Message); }
        catch (ResourceScopeAccessDeniedException exception)
        { return Problem("resource-scope-access-denied", "Resource scope access denied", 403, exception.Message); }
        catch (ResourceConcurrencyException exception)
        { return Problem("resource-version-conflict", "Resource version conflict", 409, exception.Message); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException)
        { return Problem("knowledge-projection-invalid", "Invalid Knowledge projection", 422, exception.Message); }
    }

    private static IResult Problem(string type, string title, int status, string detail) => Results.Problem(new ProblemDetails
    {
        Type = ProblemBase + type,
        Title = title,
        Status = status,
        Detail = detail
    });

    private static ResourceScopeRef? ParseScope(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : ResourceScopeRef.Parse(value);
}
