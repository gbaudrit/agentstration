using Agentstration.Api.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Security;

namespace Agentstration.Knowledge.Api.Internal;

internal static class KnowledgeDefinitionEndpoints
{
    internal static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/", (int? skip, int? take, HttpRequest http, KnowledgeDefinitionService service, CancellationToken ct) =>
            KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
            {
                var offset = skip ?? 0;
                var limit = take ?? 50;
                if (offset < 0 || limit is < 1 or > 100)
                    throw new KnowledgeProjectionException("knowledge_page_invalid", "The requested Knowledge page is invalid.");
                var page = await service.ListAsync(offset, limit + 1, ct);
                var next = page.Count > limit ? $"{http.Path}?skip={checked(offset + limit)}&take={limit}" : null;
                return Results.Ok(new PagedResponse<KnowledgeResource>(page.Take(limit).Select(item => item.Value).ToArray(), next));
            })).Produces<PagedResponse<KnowledgeResource>>().WithSummary("List visible Knowledge definitions")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/", (CreateKnowledgeRequest body, HttpResponse http, KnowledgeDefinitionService service, CancellationToken ct) =>
            KnowledgeProjectionEndpoints.ExecuteAsync(async () => Result(await service.CreateAsync(body, ct), http, StatusCodes.Status201Created)))
            .Produces<KnowledgeResource>(StatusCodes.Status201Created).WithSummary("Author a portable Knowledge definition")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}", (string scopeRef, string? resourceNamespace, string name, HttpResponse http,
            KnowledgeDefinitionService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
                Result(await service.GetAsync(Address(scopeRef, resourceNamespace, name), ct), http)))
            .Produces<KnowledgeResource>().WithSummary("Read an exact Knowledge definition")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPut("/{name}", (string scopeRef, string? resourceNamespace, string name, KnowledgeDefinition body,
            HttpContext http, KnowledgeDefinitionService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
                Result(await service.UpdateAsync(Address(scopeRef, resourceNamespace, name), body,
                    http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<KnowledgeResource>().WithSummary("Edit a Knowledge definition")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPut("/{name}/majors/{major:int}", (string scopeRef, string? resourceNamespace, string name, int major,
            SetKnowledgeMajorStateRequest body, HttpContext http, KnowledgeDefinitionService service, CancellationToken ct) =>
                KnowledgeProjectionEndpoints.ExecuteAsync(async () => Result(await service.SetMajorStateAsync(
                    Address(scopeRef, resourceNamespace, name), major, body.State, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<KnowledgeResource>().WithSummary("Change the lifecycle of a published Knowledge major")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/projections/{name}/releases", (string name, Guid uid, string scopeRef, string? resourceNamespace,
            int? skip, int? take, HttpRequest http, KnowledgeDefinitionService service, CancellationToken ct) =>
                KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
                {
                    var offset = skip ?? 0;
                    var limit = take ?? 50;
                    if (offset < 0 || limit is < 1 or > 100)
                        throw new KnowledgeProjectionException("knowledge_page_invalid", "The requested Knowledge release page is invalid.");
                    var producer = new ScopedResourceAddress(ResourceScopeRef.Parse(scopeRef),
                        ResourceNamespace.Parse(resourceNamespace), ProjectionKinds.Projection, name);
                    var page = await service.ListProjectionReleasesAsync(producer, uid, offset, limit + 1, ct);
                    var next = page.Count > limit
                        ? $"{http.Path}?uid={uid:D}&scopeRef={Uri.EscapeDataString(scopeRef)}&resourceNamespace={Uri.EscapeDataString(producer.Namespace.Value)}&skip={checked(offset + limit)}&take={limit}"
                        : null;
                    return Results.Ok(new PagedResponse<KnowledgeVersionResource>(page.Take(limit).ToArray(), next));
                })).Produces<PagedResponse<KnowledgeVersionResource>>().WithSummary("List active Knowledge releases for a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapGet("/{name}/versions", (string scopeRef, string? resourceNamespace, string name, int? skip, int? take,
            HttpRequest http, KnowledgeDefinitionService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
            {
                var offset = skip ?? 0;
                var limit = take ?? 50;
                if (offset < 0 || limit is < 1 or > 100)
                    throw new KnowledgeProjectionException("knowledge_page_invalid", "The requested Knowledge version page is invalid.");
                var page = await service.ListVersionsAsync(Address(scopeRef, resourceNamespace, name), offset, limit + 1, ct);
                var next = page.Count > limit
                    ? $"{http.Path}?scopeRef={Uri.EscapeDataString(scopeRef)}&resourceNamespace={Uri.EscapeDataString(ResourceNamespace.Parse(resourceNamespace).Value)}&skip={checked(offset + limit)}&take={limit}"
                    : null;
                return Results.Ok(new PagedResponse<KnowledgeVersionResource>(page.Take(limit).ToArray(), next));
            })).Produces<PagedResponse<KnowledgeVersionResource>>().WithSummary("List publications of an exact Knowledge definition")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/{name}/versions/{version}", (string scopeRef, string? resourceNamespace, string name, string version,
            HttpContext http, KnowledgeDefinitionService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
                Result(await service.PublishAsync(Address(scopeRef, resourceNamespace, name), version,
                    http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response, StatusCodes.Status201Created)))
            .Produces<KnowledgeVersionResource>(StatusCodes.Status201Created).WithSummary("Publish an immutable Knowledge version")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}/versions/{version}", (string scopeRef, string? resourceNamespace, string name, string version,
            HttpResponse http, KnowledgeDefinitionService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
                Result(await service.GetVersionAsync(Address(scopeRef, resourceNamespace, name), version, ct), http)))
            .Produces<KnowledgeVersionResource>().WithSummary("Read an independently retained Knowledge version")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
    }

    private static ScopedResourceAddress Address(string scopeRef, string? ns, string name) =>
        new(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(ns), KnowledgeKinds.Knowledge, name);

    private static IResult Result<T>(StoredResource<T> stored, HttpResponse http, int status = StatusCodes.Status200OK) where T : Resource
    {
        http.Headers.ETag = stored.ETag;
        return Results.Json(stored.Value, statusCode: status);
    }
}
