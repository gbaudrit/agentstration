using Agentstration.Api.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Security;

namespace Agentstration.Knowledge.Api.Internal;

internal static class KnowledgeBindingEndpoints
{
    internal static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/", (int? skip, int? take, HttpRequest http, KnowledgeBindingService service, CancellationToken ct) =>
            KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
            {
                var offset = skip ?? 0;
                var limit = take ?? 50;
                if (offset < 0 || limit is < 1 or > 100)
                    throw new KnowledgeProjectionException("knowledge_binding_page_invalid", "The requested Knowledge binding page is invalid.");
                var page = await service.ListAsync(offset, limit + 1, ct);
                var next = page.Count > limit ? $"{http.Path}?skip={checked(offset + limit)}&take={limit}" : null;
                return Results.Ok(new PagedResponse<KnowledgeBindingResource>(page.Take(limit).Select(item => item.Value).ToArray(), next));
            })).Produces<PagedResponse<KnowledgeBindingResource>>().WithSummary("List visible Knowledge bindings")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/", (CreateKnowledgeBindingRequest body, HttpResponse http, KnowledgeBindingService service, CancellationToken ct) =>
            KnowledgeProjectionEndpoints.ExecuteAsync(async () => Result(await service.CreateAsync(body, ct), http, StatusCodes.Status201Created)))
            .Produces<KnowledgeBindingResource>(StatusCodes.Status201Created).WithSummary("Create a local Knowledge binding")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}", (string scopeRef, string? resourceNamespace, string name, HttpResponse http,
            KnowledgeBindingService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
                Result(await service.GetAsync(Address(scopeRef, resourceNamespace, name), ct), http)))
            .Produces<KnowledgeBindingResource>().WithSummary("Read an exact Knowledge binding")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPut("/{name}", (string scopeRef, string? resourceNamespace, string name, KnowledgeBindingDefinition body,
            HttpContext http, KnowledgeBindingService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
                Result(await service.UpdateAsync(Address(scopeRef, resourceNamespace, name), body,
                    http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<KnowledgeBindingResource>().WithSummary("Update the selected units and adopted Knowledge version")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}/readiness", (string scopeRef, string? resourceNamespace, string name, KnowledgeBindingService service,
            CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
            {
                var stored = await service.GetAsync(Address(scopeRef, resourceNamespace, name), ct);
                var (_, status) = await service.ValidateAsync(stored.Value, ct);
                return Results.Ok(status);
            })).Produces<KnowledgeBindingStatus>().WithSummary("Check unit readiness without accessing or provisioning content")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
    }

    internal static ScopedResourceAddress Address(string scope, string? ns, string name) =>
        new(ResourceScopeRef.Parse(scope), ResourceNamespace.Parse(ns), KnowledgeKinds.Binding, name);

    internal static void MapTools(RouteGroupBuilder group)
    {
        group.MapGet("/{name}/tool-offers/preview", (string scopeRef, string? resourceNamespace, string name,
            KnowledgeToolOfferService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
                Results.Ok(await service.PreviewAsync(Address(scopeRef, resourceNamespace, name), ct))))
            .Produces<KnowledgeToolOfferProposal>().WithSummary("Preview unit-qualified names, origins and schemas for governed Knowledge operations")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/{name}/tool-offers", (string scopeRef, string? resourceNamespace, string name, KnowledgeToolOfferReview body,
            HttpRequest http, KnowledgeToolOfferService service, CancellationToken ct) =>
            KnowledgeProjectionEndpoints.ExecuteAsync(async () => Results.Ok(await service.PublishAsync(Address(scopeRef, resourceNamespace, name),
                body, http.Headers.IfMatch.FirstOrDefault(), ct))))
            .Produces<KnowledgeToolOfferPublication>().WithSummary("Publish explicitly selected operations with distinct unit-qualified names")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
    }

    internal static void MapContextProviders(RouteGroupBuilder group)
    {
        group.MapPost("/{name}/context-providers", (string scopeRef, string? resourceNamespace, string name, KnowledgeContextProviderDefinition body,
            HttpRequest http, KnowledgeContextProviderService service, CancellationToken ct) =>
            KnowledgeProjectionEndpoints.ExecuteAsync(async () => Results.Ok(await service.PublishAsync(Address(scopeRef, resourceNamespace, name),
                body, http.Headers.IfMatch.FirstOrDefault(), ct))))
            .Produces<KnowledgeContextProviderPublication>().WithSummary("Publish an individual Context Provider for one governed operation")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
    }

    internal static void MapInstances(RouteGroupBuilder group)
    {
        group.MapPost("/{name}/instances", (string scopeRef, string? resourceNamespace, string name, bool? adoptChanges, HttpRequest http,
            KnowledgeInstanceService service, CancellationToken ct) => KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
            {
                var instance = await service.ResolveManualAsync(Address(scopeRef, resourceNamespace, name),
                    http.Headers["Idempotency-Key"].FirstOrDefault(), adoptChanges == true, ct);
                var status = instance.Status.ProvisioningState == ProvisioningState.Succeeded ? StatusCodes.Status200OK : StatusCodes.Status202Accepted;
                http.HttpContext.Response.Headers.ETag = instance.ETag;
                return Results.Json(KnowledgeInstanceService.View(instance), statusCode: status);
            })).Produces<KnowledgeInstanceView>().Produces<KnowledgeInstanceView>(StatusCodes.Status202Accepted)
            .WithSummary("Resolve or provision a Knowledge instance from an approved local binding")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}/instances/{instanceName}", (string scopeRef, string? resourceNamespace, string name,
            string instanceName, HttpResponse response, KnowledgeInstanceService service, CancellationToken ct) =>
            KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
            {
                var stored = await service.GetForAdoptionAsync(Address(scopeRef, resourceNamespace, name), instanceName, ct);
                response.Headers.ETag = stored.ETag;
                return Results.Ok(KnowledgeInstanceService.View(stored.Value));
            })).Produces<KnowledgeInstanceView>().WithSummary("Read the exact Knowledge instance for adoption")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/instances/{instanceName}/adoption", (string scopeRef, string? resourceNamespace, string name,
            string instanceName, HttpContext http, KnowledgeInstanceService service, CancellationToken ct) =>
            KnowledgeProjectionEndpoints.ExecuteAsync(async () =>
            {
                var adopted = await service.AdoptAsync(Address(scopeRef, resourceNamespace, name), instanceName,
                    http.Request.Headers.IfMatch.FirstOrDefault(), ct);
                http.Response.Headers.ETag = adopted.ETag;
                return Results.Ok(KnowledgeInstanceService.View(adopted.Value));
            })).Produces<KnowledgeInstanceView>().WithSummary("Adopt a compatible binding on an exact Knowledge instance")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
    }

    private static IResult Result(StoredResource<KnowledgeBindingResource> stored, HttpResponse http, int status = StatusCodes.Status200OK)
    {
        http.Headers.ETag = stored.ETag;
        return Results.Json(stored.Value, statusCode: status);
    }
}
