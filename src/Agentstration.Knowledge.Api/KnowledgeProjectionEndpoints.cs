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

    public static void Map(RouteGroupBuilder sources, RouteGroupBuilder projections)
    {
        sources.MapPost("/{name}/projections", StartAsync)
            .WithSummary("Project exact Data Source acquisitions into an immutable Knowledge Snapshot")
            .Produces<KnowledgeProjectionResource>(StatusCodes.Status202Accepted)
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        sources.MapGet("/{name}/projections", ListAsync)
            .WithSummary("List Knowledge projection history")
            .Produces<IEnumerable<KnowledgeProjectionResource>>()
            .RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        projections.MapGet("/{id}", GetAsync)
            .WithSummary("Get a Knowledge projection")
            .Produces<KnowledgeProjectionResource>()
            .RequireAuthorization(AgentstrationPolicies.CanReadRuns);
    }

    public static void MapDefinitions(IEndpointRouteBuilder endpoints)
    {
        var definitions = endpoints.MapGroup("/api/projections").WithTags("Projections");
        definitions.MapGet("/", (int? skip, int? take, HttpRequest http, ProjectionManagementService service, CancellationToken ct) =>
            ExecuteAsync(async () =>
            {
                var offset = skip ?? 0;
                var limit = take ?? 50;
                if (offset < 0 || limit is < 1 or > 100)
                    throw new KnowledgeProjectionException("projection_page_invalid", "The requested Projection page is invalid.");
                var items = await service.ListAsync(offset, limit + 1, ct);
                var next = items.Count > limit ? $"{http.Path}?skip={checked(offset + limit)}&take={limit}" : null;
                return Results.Ok(new PagedResponse<ProjectionResource>(items.Take(limit).Select(item => item.Value).ToArray(), next));
            })).Produces<PagedResponse<ProjectionResource>>().WithSummary("List visible Projection definitions")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        definitions.MapPost("/", (CreateProjectionRequest body, HttpResponse response, ProjectionManagementService service, CancellationToken ct) =>
            ExecuteAsync(async () => DefinitionResult(await service.CreateAsync(body, ct), response, StatusCodes.Status201Created)))
            .Produces<ProjectionResource>(StatusCodes.Status201Created).WithSummary("Create a reusable Projection definition")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        definitions.MapGet("/{name}", (string scopeRef, string? resourceNamespace, string name, HttpResponse response,
            ProjectionManagementService service, CancellationToken ct) => ExecuteAsync(async () => DefinitionResult(
                await service.GetAsync(ProjectionAddress(scopeRef, resourceNamespace, name), ct), response)))
            .Produces<ProjectionResource>().WithSummary("Read an exact Projection definition")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        definitions.MapPut("/{name}", (string scopeRef, string? resourceNamespace, string name, ProjectionDefinition body, HttpContext http,
            ProjectionManagementService service, CancellationToken ct) => ExecuteAsync(async () => DefinitionResult(
                await service.UpdateAsync(ProjectionAddress(scopeRef, resourceNamespace, name), body,
                    http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<ProjectionResource>().WithSummary("Update an exact Projection definition")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        definitions.MapPost("/{name}/runs", (string scopeRef, string? resourceNamespace, string name, StartKnowledgeProjectionRequest body,
            HttpResponse response, ProjectionManagementService definitions, KnowledgeProjectionService execution, CancellationToken ct) =>
            ExecuteAsync(async () =>
            {
                var exact = await definitions.GetAsync(ProjectionAddress(scopeRef, resourceNamespace, name), ct);
                var run = await execution.AdmitProjectionAsync(ProjectionManagementService.Reference(exact.Value), body, ct);
                response.Headers.Location = $"/api/projection-runs/{Uri.EscapeDataString(run.Value.Name)}?namespace={Uri.EscapeDataString(run.Value.Namespace.Value)}";
                response.Headers.ETag = run.ETag;
                return Results.Json(run.Value, statusCode: StatusCodes.Status202Accepted);
            })).Produces<KnowledgeProjectionResource>(StatusCodes.Status202Accepted).WithSummary("Start a Projection run against exact inputs")
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        endpoints.MapGet("/api/projection-runs/{id}", GetAsync).Produces<KnowledgeProjectionResource>()
            .WithSummary("Read the state and provenance of a Projection run").RequireAuthorization(AgentstrationPolicies.CanReadRuns);
    }

    private static ScopedResourceAddress ProjectionAddress(string scope, string? ns, string name) =>
        new(ResourceScopeRef.Parse(scope), ResourceNamespace.Parse(ns), ProjectionKinds.Projection, name);

    private static IResult DefinitionResult(StoredResource<ProjectionResource> stored, HttpResponse response, int status = StatusCodes.Status200OK)
    {
        response.Headers.ETag = stored.ETag;
        return Results.Json(stored.Value, statusCode: status);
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
            return Results.Json(stored.Value, statusCode: StatusCodes.Status202Accepted);
        });

    private static Task<IResult> ListAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        KnowledgeProjectionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () => Results.Ok(
            await service.ListAsync(new(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef)), cancellationToken)));

    private static Task<IResult> GetAsync(
        string id,
        string? @namespace,
        HttpResponse response,
        KnowledgeProjectionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var stored = await service.GetAsync(id, ResourceNamespace.Parse(@namespace), cancellationToken);
            response.Headers.ETag = stored.ETag;
            return Results.Ok(stored.Value);
        });

    private static string Location(KnowledgeProjectionResource value) =>
        $"/api/knowledgeprojections/{Uri.EscapeDataString(value.Name)}?namespace={Uri.EscapeDataString(value.Namespace.Value)}";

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
