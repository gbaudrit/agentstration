using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Security;

namespace Agentstration.Web.Api.Models;

internal static class ResourceLifecycleEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var lifecycle = endpoints.MapGroup("/api/management/resource-lifecycle");
        lifecycle.MapGet("", ListAsync).Produces<ResourceLifecyclePage>()
            .WithSummary("List lifecycle metadata for an administered resource scope")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        lifecycle.MapGet("/{uid:guid}", GetAsync).Produces<ResourceLifecycleSnapshot>()
            .WithSummary("Get lifecycle metadata for an exact resource or publication")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        lifecycle.MapPut("/{uid:guid}", PutAsync).Produces<ResourceLifecycleSnapshot>()
            .WithSummary("Change the listing or deprecation of an exact resource or publication")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
    }

    private static Task<IResult> ListAsync(string scopeRef, ResourceLifecycleService service, CancellationToken token,
        int offset = 0, int limit = 50) => ExecuteAsync(async () =>
        Results.Ok(await service.ListAsync(ResourceScopeRef.Parse(scopeRef), offset, limit, token)));

    private static Task<IResult> GetAsync(Guid uid, string? version, HttpResponse response,
        ResourceLifecycleService service, CancellationToken token) => ExecuteAsync(async () =>
        Result(response, await service.GetAsync(uid, version, token)));

    private static Task<IResult> PutAsync(Guid uid, ResourceLifecycleChange body, HttpRequest request, HttpResponse response,
        ResourceLifecycleService service, CancellationToken token) => ExecuteAsync(async () =>
    {
        if (body.Target?.Uid != uid)
            throw new ResourceLifecycleException("resource_lifecycle_target_invalid", "The lifecycle target must match the route UID.");
        var changed = await service.ChangeAsync(body, request.Headers.IfMatch.FirstOrDefault(), token);
        return Result(response, changed);
    });

    private static IResult Result(HttpResponse response, ResourceLifecycleSnapshot snapshot)
    {
        if (snapshot.ETag is { } etag) response.Headers.ETag = etag;
        return Results.Ok(snapshot);
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (ResourceLifecycleException exception)
        {
            var statusCode = exception.Code switch
            {
                "resource_lifecycle_target_not_found" => StatusCodes.Status404NotFound,
                "resource_lifecycle_managed" => StatusCodes.Status403Forbidden,
                _ => StatusCodes.Status422UnprocessableEntity
            };
            return Results.Problem(statusCode: statusCode, title: "Resource lifecycle operation failed", detail: exception.Message,
                extensions: new Dictionary<string, object?> { ["code"] = exception.Code });
        }
        catch (ResourceConcurrencyException exception)
        { return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Resource lifecycle metadata changed", detail: exception.Message); }
        catch (ResourceScopeAccessDeniedException)
        { return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Resource scope access denied"); }
        catch (Exception exception) when (exception is FormatException or ArgumentException or ResourceScopePolicyException)
        { return Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Invalid resource lifecycle operation"); }
    }
}
