using Agentstration.Api.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage;
using Agentstration.Web.Security;

namespace Agentstration.DataSpaces.Api;

public static class DataSpacesApi
{
    public static IEndpointRouteBuilder MapDataSpacesApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/data-spaces").WithTags("DataSpaces");
        group.MapGet("/", (int? skip, int? take, HttpRequest http, DataSpaceService spaces, CancellationToken ct) =>
            ExecuteAsync(async () =>
            {
                var count = take ?? 50;
                if (count is < 1 or > 100)
                    throw new DataSpaceException("data_space_page_invalid", "The page size must be between 1 and 100.");
                var offset = skip ?? 0;
                var values = await spaces.ListAsync(offset, count + 1, ct);
                var next = values.Count > count ? $"{http.Path}?skip={checked(offset + count)}&take={count}" : null;
                return Results.Ok(new PagedResponse<DataSpaceResource>(values.Take(count).Select(stored => stored.Value).ToArray(), next));
            })).Produces<PagedResponse<DataSpaceResource>>().WithSummary("List visible DataSpaces")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);

        group.MapGet("/{name}", (string scopeRef, string? resourceNamespace, string name, HttpResponse http,
            DataSpaceService spaces, CancellationToken ct) => ExecuteAsync(async () => Result(
                await spaces.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name, ct), http)))
            .Produces<DataSpaceResource>().WithSummary("Get an exact DataSpace")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);

        group.MapPost("/", (CreateDataSpaceRequest body, HttpResponse http, DataSpaceService spaces, CancellationToken ct) =>
            ExecuteAsync(async () => Result(await spaces.CreateAsync(body, ct), http, StatusCodes.Status201Created)))
            .Produces<DataSpaceResource>(StatusCodes.Status201Created).WithSummary("Create a DataSpace")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);

        group.MapPost("/{name}/adopt", (string scopeRef, string? resourceNamespace, string name, AdoptDataSpaceModelRequest body,
            HttpContext http, DataSpaceService spaces, CancellationToken ct) => ExecuteAsync(async () => Result(
                await spaces.AdoptAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name,
                    body, http.Request.Headers.IfMatch.FirstOrDefault(), ct), http.Response)))
            .Produces<DataSpaceResource>().WithSummary("Adopt an exact model revision")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/ingestion-tools", (string scopeRef, string? resourceNamespace, string name,
            PublishDataSpaceIngestionToolRequest body, IDataSpaceIngestionToolPublisher publisher, CancellationToken ct) =>
            ExecuteAsync(async () =>
            {
                var target = body.Design?.Destination;
                if (target is null || target.Address != new ScopedResourceAddress(ResourceScopeRef.Parse(scopeRef),
                    ResourceNamespace.Parse(resourceNamespace), DataSpaceResourceKinds.DataSpace, name))
                    throw new DataSpaceException("data_space_tool_destination_mismatch", "The Tool must use the route's exact DataSpace.");
                return Results.Ok(await publisher.PublishAsync(target, body, ct));
            })).Produces<ResourceReference>().WithSummary("Publish a governed DataSpace ingestion Tool")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/related-ingestions", (string scopeRef, string? resourceNamespace, string name,
            DataSpaceRelatedIngestionRequest body, IDataSpaceRelatedIngestion ingestion, CancellationToken ct) =>
            ExecuteAsync(async () => Results.Ok(await ingestion.PublishAsync(new(ResourceScopeRef.Parse(scopeRef),
                ResourceNamespace.Parse(resourceNamespace), DataSpaceResourceKinds.DataSpace, name), body, ct))))
            .Produces<DataSpaceRelatedPublication>().WithSummary("Publish related DataSpace entity sets atomically")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/writes", (string scopeRef, string? resourceNamespace, string name, Guid dataSpaceUid,
            DataSpaceWriteRequest body, IDataSpaceWriteService writes, CancellationToken ct) => ExecuteAsync(async () =>
            {
                var address = new ScopedResourceAddress(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace),
                    DataSpaceResourceKinds.DataSpace, name);
                return Results.Ok(await writes.WriteAsync(new(address, dataSpaceUid, body.ModelRevisionUid), body, ct));
            })).Produces<DataSpaceWriteReceipt>().WithSummary("Apply a governed DataSpace write")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapDelete("/{name}", (string scopeRef, string? resourceNamespace, string name,
            HttpRequest http, DataSpaceService spaces, CancellationToken ct) => ExecuteAsync(async () =>
            {
                await spaces.DeleteAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(resourceNamespace), name,
                    http.Headers.IfMatch.FirstOrDefault(), ct);
                return Results.NoContent();
            })).Produces(StatusCodes.Status204NoContent).WithSummary("Delete a DataSpace")
            .RequireAuthorization(AgentstrationPolicies.CanDeleteResources);
        DataMaterializationEndpoints.Map(endpoints);
        return endpoints;
    }

    private static IResult Result(StoredResource<DataSpaceResource> stored, HttpResponse response, int status = StatusCodes.Status200OK)
    {
        response.Headers.ETag = stored.ETag;
        return Results.Json(stored.Value, statusCode: status);
    }

    internal static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (DataSpaceException error) { return Problem(error.Code, error.Message, error.Status); }
        catch (StorageException error) { return Problem(error.Code, error.Message, error.StatusCode); }
        catch (SchemaBindingResolutionException error) { return Problem(error.Code, error.Message, error.Code == "schema_reference_forbidden" ? 403 : 422); }
        catch (SchemaValidationException error) { return Problem(error.Code, error.Message, 422); }
        catch (ResourceConcurrencyException error) { return Problem("data_space_revision_conflict", error.Message, 409); }
        catch (ResourceScopeAccessDeniedException error) { return Problem("data_space_access_denied", error.Message, 403); }
        catch (AuthorizationDeniedException error) { return Problem("data_space_access_denied", error.Message, 403); }
        catch (Exception error) when (error is ResourceScopePolicyException or ArgumentException or FormatException)
        { return Problem("data_space_invalid", error.Message, 422); }
    }

    private static IResult Problem(string code, string message, int status) =>
        Results.Problem(statusCode: status, detail: message, extensions: new Dictionary<string, object?> { ["code"] = code });
}
