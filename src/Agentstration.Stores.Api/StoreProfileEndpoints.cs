using Agentstration.Api.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Security;

namespace Agentstration.Stores.Api;

internal static class StoreProfileEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/store-profiles").WithTags("StoreProfiles");
        group.MapPost("/compatible-types", (StorageRevisionReference backend, string? scopeRef, string? resourceNamespace,
            StoreProfileManagementService profiles, CancellationToken ct) => StoresApi.ExecuteAsync(async () => Results.Ok(
                await profiles.ListStoreTypesAsync(backend, scopeRef is null ? null : ResourceScopeRef.Parse(scopeRef),
                    ResourceNamespace.Parse(resourceNamespace), ct))))
            .Produces<IReadOnlyList<StoreProfileTypeOption>>().WithSummary("List compatible Store types for an exact Storage")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapGet("/", (int? skip, int? take, HttpRequest http, StoreProfileManagementService profiles, CancellationToken ct) =>
            StoresApi.ExecuteAsync(async () =>
            {
                var count = take ?? 50;
                var offset = skip ?? 0;
                if (offset < 0 || count is < 1 or > 100)
                    throw new StoreException("store_profile_page_invalid", "The Store profile page is invalid.");
                var items = await profiles.ListAsync(offset, count + 1, ct);
                var next = items.Count > count ? $"{http.Path}?skip={checked(offset + count)}&take={count}" : null;
                return Results.Ok(new PagedResponse<StoreProfileDefinitionResource>(items.Take(count).Select(item => item.Value).ToArray(), next));
            })).Produces<PagedResponse<StoreProfileDefinitionResource>>().WithSummary("List visible Store profiles")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/", (CreateStoreProfileDefinitionRequest request, HttpResponse http,
            StoreProfileManagementService profiles, CancellationToken ct) =>
            StoresApi.ExecuteAsync(async () => StoresApi.Result(await profiles.CreateAsync(request, ct), http, StatusCodes.Status201Created)))
            .Produces<StoreProfileDefinitionResource>(StatusCodes.Status201Created).WithSummary("Create a Store profile definition")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}", (string scopeRef, string? resourceNamespace, string name, HttpResponse http,
            StoreProfileManagementService profiles, CancellationToken ct) =>
            StoresApi.ExecuteAsync(async () => StoresApi.Result(
                await profiles.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name, ct), http)))
            .Produces<StoreProfileDefinitionResource>().WithSummary("Get an exact Store profile definition")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPut("/{name}", (string scopeRef, string? resourceNamespace, string name, StoreProfileProperties body,
            HttpContext http, StoreProfileManagementService profiles, CancellationToken ct) => StoresApi.ExecuteAsync(async () =>
                StoresApi.Result(await profiles.UpdateAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    name, body, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<StoreProfileDefinitionResource>().WithSummary("Update an editable Store profile definition")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/versions/{version}", (string scopeRef, string? resourceNamespace, string name, string version, HttpContext http,
            StoreProfileManagementService profiles, CancellationToken ct) => StoresApi.ExecuteAsync(async () =>
                StoresApi.Result(await profiles.PublishAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    name, version, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response, StatusCodes.Status201Created)))
            .Produces<StoreProfileVersionResource>(StatusCodes.Status201Created).WithSummary("Publish an immutable Store profile version")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}/versions/{version}", (string scopeRef, string? resourceNamespace, string name, string version, HttpResponse http,
            StoreProfileManagementService profiles, CancellationToken ct) => StoresApi.ExecuteAsync(async () =>
                StoresApi.Result(await profiles.GetVersionAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    name, version, ct), http)))
            .Produces<StoreProfileVersionResource>().WithSummary("Get an exact Store profile publication")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
    }
}
