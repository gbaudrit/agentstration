using Agentstration.Api.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage;
using Agentstration.Web.Security;

namespace Agentstration.Stores.Api;

public static class StoresApi
{
    public static IEndpointRouteBuilder MapStoresApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/stores").WithTags("Stores");
        group.MapGet("/", (int? skip, int? take, bool? selectable, HttpRequest http, StoreService spaces, CancellationToken ct) =>
            ExecuteAsync(async () =>
            {
                var count = take ?? 50;
                if (count is < 1 or > 100)
                    throw new StoreException("store_page_invalid", "The page size must be between 1 and 100.");
                var offset = skip ?? 0;
                var values = await spaces.ListAsync(offset, count + 1, selectable == true, ct);
                var selectionQuery = selectable == true ? "&selectable=true" : "";
                var next = values.Count > count ? $"{http.Path}?skip={checked(offset + count)}&take={count}{selectionQuery}" : null;
                return Results.Ok(new PagedResponse<StoreResource>(values.Take(count).Select(stored => stored.Value).ToArray(), next));
            })).Produces<PagedResponse<StoreResource>>().WithSummary("List visible Stores")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);

        group.MapGet("/{name}", (string scopeRef, string? resourceNamespace, string name, HttpResponse http,
            StoreService spaces, CancellationToken ct) => ExecuteAsync(async () => Result(
                await spaces.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name, ct), http)))
            .Produces<StoreResource>().WithSummary("Get an exact Store")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);

        group.MapPost("/", (CreateStoreRequest body, HttpResponse http, StoreService stores, StoreBindingService bindings, CancellationToken ct) =>
            ExecuteAsync(async () =>
            {
                var reserved = await stores.CreateAsync(body, ct);
                var observed = await bindings.ReconcileManualAsync(reserved, ct);
                var status = observed.Value.Status.ProvisioningState is ProvisioningState.Accepted or ProvisioningState.Creating
                    ? StatusCodes.Status202Accepted : StatusCodes.Status201Created;
                return Result(observed, http, status);
            }))
            .Produces<StoreResource>(StatusCodes.Status201Created).WithSummary("Reserve a Store from an exact Store profile publication")
            .Produces<StoreResource>(StatusCodes.Status202Accepted)
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/bindings/preview", (ManualStoreBindingRequest body, StoreBindingService bindings, CancellationToken ct) =>
            ExecuteAsync(async () => Results.Ok(await bindings.PreviewManualAsync(body, ct))))
            .Produces<StoreBindingPreview>().WithSummary("Preview an existing Store or an exact publication")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/bindings", (ManualStoreBindingRequest body, StoreBindingService bindings, CancellationToken ct) =>
            ExecuteAsync(async () =>
            {
                var store = await bindings.ResolveManualAsync(body, ct);
                return store.Status.ProvisioningState switch
                {
                    ProvisioningState.Succeeded => Results.Ok(store),
                    ProvisioningState.Accepted or ProvisioningState.Creating => Results.Json(store, statusCode: StatusCodes.Status202Accepted),
                    _ => Results.Json(store, statusCode: StatusCodes.Status409Conflict)
                };
            }))
            .Produces<StoreResource>().Produces<StoreResource>(StatusCodes.Status202Accepted).Produces<StoreResource>(StatusCodes.Status409Conflict)
            .WithSummary("Resolve or provision a Store binding")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/provisioning", (string scopeRef, string? resourceNamespace, string name, HttpResponse http,
            StoreService stores, StoreBindingService bindings, CancellationToken ct) => ExecuteAsync(async () =>
            {
                var store = await stores.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name, ct);
                var observed = await bindings.ReconcileManualAsync(store, ct);
                return Result(observed, http, observed.Value.Status.ProvisioningState is ProvisioningState.Accepted or ProvisioningState.Creating
                    ? StatusCodes.Status202Accepted : StatusCodes.Status200OK);
            }))
            .Produces<StoreResource>().Produces<StoreResource>(StatusCodes.Status202Accepted)
            .WithSummary("Recover the exact Store reservation or observe a ready allocation")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}/retirement", (string scopeRef, string? resourceNamespace, string name,
            StoreRetirementService retirement, CancellationToken ct) => ExecuteAsync(async () => Results.Ok(
                await retirement.PreviewAsync(new(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    StoreResourceKinds.Store, name), ct))))
            .Produces<StoreRetirementPreview>().WithSummary("Read Store retention and retirement eligibility")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/{name}/retirement", (string scopeRef, string? resourceNamespace, string name, HttpContext http,
            StoreRetirementService retirement, CancellationToken ct) => ExecuteAsync(async () =>
            {
                var store = await retirement.RetireAsync(new(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    StoreResourceKinds.Store, name), http.Request.Headers.IfMatch.FirstOrDefault(), ct);
                return Result(store, http.Response, store.Value.Status.ProvisioningState == ProvisioningState.Deleting
                    ? StatusCodes.Status202Accepted : StatusCodes.Status200OK);
            }))
            .Produces<StoreResource>().Produces<StoreResource>(StatusCodes.Status202Accepted).WithSummary("Retire the exact Store")
            .RequireAuthorization(AgentstrationPolicies.CanDeleteResources);
        group.MapGet("/{name}/producers", (string scopeRef, string? resourceNamespace, string name,
            StoreProducerRegistry producers, CancellationToken ct) => ExecuteAsync(async () => Results.Ok(
                await producers.ObserveAsync(new(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    StoreResourceKinds.Store, name), ct))))
            .Produces<StoreProducerInventory>().WithSummary("Read Store producer freshness and publications")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapGet("/{name}/producer-candidates", (string scopeRef, string? resourceNamespace, string name,
            StoreProducerRegistry producers, CancellationToken ct) => ExecuteAsync(async () => Results.Ok(
                await producers.ListCandidatesAsync(new(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    StoreResourceKinds.Store, name), ct))))
            .Produces<IReadOnlyList<StoreProducerCandidate>>().WithSummary("List authorized producers with an exact destination in the Store")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPut("/{name}/producers/{bindingUid:guid}", (string scopeRef, string? resourceNamespace, string name,
            Guid bindingUid, StoreProducerBindingInput body, HttpContext http, StoreProducerRegistry producers, CancellationToken ct) =>
            ExecuteAsync(async () => Result(await producers.ConfigureAsync(
                new(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), StoreResourceKinds.Store, name),
                bindingUid, body, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<StoreResource>().WithSummary("Configure a producer binding on a verified Store write scope")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/producers/{bindingUid:guid}/refresh", (string scopeRef, string? resourceNamespace, string name,
            Guid bindingUid, StoreProducerRefreshService refresh, CancellationToken ct) => ExecuteAsync(async () =>
                Results.Ok(await refresh.RefreshAsync(new(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    StoreResourceKinds.Store, name), bindingUid, ct))))
            .Produces<StoreProducerStatus>().WithSummary("Refresh one governed Store producer")
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        group.MapDelete("/{name}/producers/{bindingUid:guid}", (string scopeRef, string? resourceNamespace, string name,
            Guid bindingUid, HttpContext http, StoreProducerRegistry producers, CancellationToken ct) =>
            ExecuteAsync(async () => Result(await producers.DetachAsync(
                new(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), StoreResourceKinds.Store, name),
                bindingUid, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<StoreResource>().WithSummary("Detach a producer and retain previously published content")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);

        group.MapPost("/{name}/adopt/preview", (string scopeRef, string? resourceNamespace, string name, AdoptStoreModelRequest body,
            HttpContext http, StoreService spaces, CancellationToken ct) => ExecuteAsync(async () => Results.Ok(
                await spaces.PreviewAdoptionAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name,
                    body, http.Request.Headers.IfMatch.FirstOrDefault(), ct))))
            .Produces<StoreModelAdoptionPreview>().WithSummary("Check provider compatibility and preview Store model changes")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/adopt", (string scopeRef, string? resourceNamespace, string name, AdoptStoreModelRequest body,
            HttpContext http, StoreService spaces, CancellationToken ct) => ExecuteAsync(async () => Result(
                await spaces.AdoptAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name,
                    body, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<StoreResource>().WithSummary("Adopt an exact model revision")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPut("/{name}/profile", (string scopeRef, string? resourceNamespace, string name, StoreProfileVersionReference body,
            HttpContext http, StoreService stores, CancellationToken ct) => ExecuteAsync(async () => Result(
                await stores.AdoptProfileAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name,
                    body, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<StoreResource>().WithSummary("Adopt a compatible Store profile version without relocating data")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPut("/{name}/collections", (string scopeRef, string? resourceNamespace, string name,
            IReadOnlyList<Agentstration.Storage.Contracts.StoreDocumentCollection> body, HttpContext http,
            StoreService stores, CancellationToken ct) => ExecuteAsync(async () => Result(
                await stores.ReplaceCollectionsAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name,
                    body, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<StoreResource>().WithSummary("Replace document collection declarations on an exact Store")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/ingestion-tools", (string scopeRef, string? resourceNamespace, string name,
            PublishStoreIngestionToolRequest body, IStoreIngestionToolPublisher publisher, CancellationToken ct) =>
            ExecuteAsync(async () =>
            {
                var target = body.Design?.Destination;
                if (target is null || target.Address != new ScopedResourceAddress(ResourceScopeRef.Parse(scopeRef),
                    ResourceNamespace.Parse(resourceNamespace), StoreResourceKinds.Store, name))
                    throw new StoreException("store_tool_destination_mismatch", "The Tool must use the route's exact Store.");
                return Results.Ok(await publisher.PublishAsync(target, body, ct));
            })).Produces<ResourceReference>().WithSummary("Publish a governed Store ingestion Tool")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/related-ingestions", (string scopeRef, string? resourceNamespace, string name,
            StoreRelatedIngestionRequest body, IStoreRelatedIngestion ingestion, CancellationToken ct) =>
            ExecuteAsync(async () => Results.Ok(await ingestion.PublishAsync(new(ResourceScopeRef.Parse(scopeRef),
                ResourceNamespace.Parse(resourceNamespace), StoreResourceKinds.Store, name), body, ct))))
            .Produces<StoreRelatedPublication>().WithSummary("Publish related Store entity sets atomically")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/writes", (string scopeRef, string? resourceNamespace, string name, Guid storeUid,
            StoreWriteRequest body, IStoreWriteService writes, CancellationToken ct) => ExecuteAsync(async () =>
            {
                var address = new ScopedResourceAddress(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    StoreResourceKinds.Store, name);
                return Results.Ok(await writes.WriteAsync(new(address, storeUid, body.ModelRevisionUid), body, ct));
            })).Produces<StoreWriteReceipt>().WithSummary("Apply a governed Store write")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapDelete("/{name}", (string scopeRef, string? resourceNamespace, string name,
            HttpRequest http, StoreService spaces, CancellationToken ct) => ExecuteAsync(async () =>
            {
                await spaces.DeleteAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name,
                    http.Headers.IfMatch.FirstOrDefault(), ct);
                return Results.NoContent();
            })).Produces(StatusCodes.Status204NoContent).WithSummary("Delete a Store")
            .RequireAuthorization(AgentstrationPolicies.CanDeleteResources);
        DataMaterializationEndpoints.Map(endpoints);
        StoreProfileEndpoints.Map(endpoints);
        return endpoints;
    }

    internal static IResult Result<T>(StoredResource<T> stored, HttpResponse response, int status = StatusCodes.Status200OK)
        where T : Resource
    {
        response.Headers.ETag = stored.ETag;
        return Results.Json(stored.Value, statusCode: status);
    }

    internal static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (StoreException error) { return Problem(error.Code, error.Message, error.Status); }
        catch (StorageException error)
        {
            return Results.Problem(statusCode: error.StatusCode, title: error.Code, detail: error.Message,
                extensions: new Dictionary<string, object?> { ["code"] = error.Code, ["validationIssues"] = error.ValidationIssues });
        }
        catch (SchemaBindingResolutionException error) { return Problem(error.Code, error.Message, error.Code == "schema_reference_forbidden" ? 403 : 422); }
        catch (SchemaValidationException error) { return Problem(error.Code, error.Message, 422); }
        catch (ResourceConcurrencyException error) { return Problem("store_revision_conflict", error.Message, 409); }
        catch (ResourceScopeAccessDeniedException error) { return Problem("store_access_denied", error.Message, 403); }
        catch (Exception error) when (error is ResourceScopePolicyException or ArgumentException or FormatException)
        { return Problem("store_invalid", error.Message, 422); }
    }

    private static IResult Problem(string code, string message, int status) =>
        Results.Problem(statusCode: status, detail: message, extensions: new Dictionary<string, object?> { ["code"] = code });
}
