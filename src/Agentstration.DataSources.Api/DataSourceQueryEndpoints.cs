using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Web.Security;

namespace Agentstration.DataSources.Api.Internal;

internal static class DataSourceQueryEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/datasourcequeries");
        group.MapGet("/", (Guid sourceUid, string scopeRef, DataSourceQueryService service, IResourceLifecycleStore lifecycle, CancellationToken ct) => Run(async () =>
        {
            var listed = await lifecycle.FilterListedAsync(await service.ListAsync(ResourceScopeRef.Parse(scopeRef), sourceUid, ct), ct);
            return Results.Ok(listed.Select(value => value.Value).ToArray());
        }))
            .Produces<IReadOnlyList<DataSourceQueryResource>>().RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/", (DataSourceQueryResource body, HttpResponse response, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
        {
            var saved = await service.CreateAsync(body, ct); response.Headers.ETag = saved.ETag; return Results.Json(saved.Value, statusCode: 201);
        })).Produces<DataSourceQueryResource>(201).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/tools", (Guid sourceUid, string scopeRef, DataSourceQueryToolService service, CancellationToken ct) => Run(async () =>
            Results.Ok(await service.ListAsync(ResourceScopeRef.Parse(scopeRef), sourceUid, ct))))
            .Produces<IReadOnlyList<DataSourceQueryToolPublication>>().RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapGet("/tools/set", (Guid sourceUid, string scopeRef, DataSourceQueryToolService service, CancellationToken ct) => Run(async () =>
        {
            var toolSet = await service.GetToolSetAsync(ResourceScopeRef.Parse(scopeRef), sourceUid, ct);
            return toolSet is null ? Results.NoContent() : Results.Ok(toolSet);
        })).Produces<ResourceReference>().Produces(204).RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPut("/tools/set", (Guid sourceUid, string scopeRef, DataSourceQueryToolService service, CancellationToken ct) => Run(async () =>
        {
            var toolSet = await service.SynchronizeToolSetAsync(ResourceScopeRef.Parse(scopeRef), sourceUid, ct);
            return toolSet is null ? Results.NoContent() : Results.Ok(toolSet);
        })).Produces<ResourceReference>().Produces(204).RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/authoring", (string sourceName, string sourceScope, string sourceNamespace, Guid sourceUid,
            string scopeRef, string? acquisitionId, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
            Results.Ok(await service.AuthoringSourceAsync(new(sourceName, ResourceScopeRef.Parse(sourceScope), ResourceNamespace.Parse(sourceNamespace)),
                sourceUid, ResourceScopeRef.Parse(scopeRef), acquisitionId, ct))))
            .Produces<DataSourceDocumentDescription>().RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapGet("/record-schema", (string sourceName, string sourceScope, string sourceNamespace, Guid sourceUid,
            string scopeRef, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
            Results.Ok(await service.DescribeRecordSchemaAsync(new(sourceName, ResourceScopeRef.Parse(sourceScope), ResourceNamespace.Parse(sourceNamespace)),
                sourceUid, ResourceScopeRef.Parse(scopeRef), ct))))
            .Produces<System.Text.Json.JsonElement>().RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/preview", (DataSourceQueryPreviewRequest body, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
            Results.Ok(await service.PreviewAsync(body, ct))))
            .Produces<DataSourceQueryPreview>().RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/default", (string scopeRef, EnsureDataSourceDefaultQueryRequest body, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
        {
            var value = await service.EnsureDefaultAsync(ResourceScopeRef.Parse(scopeRef), body.Source, body.SourceUid, ct);
            return value is null ? Results.NoContent() : Results.Ok(value);
        })).Produces<DataSourceQueryResource>().RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}/exposure", (string name, string scopeRef, string? @namespace,
            DataSourceQueryService service, DataSourceQueryToolService tools, CancellationToken ct) => Run(async () =>
        {
            var owner = await service.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name, ct);
            return Results.Ok(await tools.ExposureAsync(owner.Value, ct));
        })).Produces<DataSourceQueryExposure>().RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPut("/{name}/exposure", (string name, string scopeRef, string? @namespace, DataSourceQueryExposureRequest body,
            DataSourceQueryService service, DataSourceQueryToolService tools, CancellationToken ct) => Run(async () =>
        {
            var owner = await service.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name, ct);
            var latest = body.Enabled && body.UpdateToLatest
                ? (await service.VersionsAsync(owner.Value.ScopeRef!.Value, owner.Value.Namespace, owner.Value.Name, ct)).FirstOrDefault()?.Version
                : null;
            return Results.Ok(await tools.SetExposureAsync(owner.Value, body.Enabled, latest, ct));
        })).Produces<DataSourceQueryExposure>().RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}", (string name, string scopeRef, string? @namespace, HttpResponse response, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
        {
            var saved = await service.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name, ct);
            response.Headers.ETag = saved.ETag; return Results.Ok(saved.Value);
        })).Produces<DataSourceQueryResource>().RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPut("/{name}", (string name, string scopeRef, string? @namespace, DataSourceQueryProperties body, HttpRequest request,
            HttpResponse response, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
        {
            var saved = await service.UpdateAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name,
                body, request.Headers.IfMatch.FirstOrDefault(), ct);
            response.Headers.ETag = saved.ETag; return Results.Ok(saved.Value);
        })).Produces<DataSourceQueryResource>().RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapGet("/{name}/versions", (string name, string scopeRef, string? @namespace, bool? selectable, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
            Results.Ok(await service.VersionsAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name, ct,
                selectable: selectable is true))))
            .Produces<IReadOnlyList<DataSourceQueryVersionResource>>().RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.MapPost("/{name}/versions", (string name, string scopeRef, string? @namespace, PublishDataSourceQueryRequest body,
            HttpRequest request, HttpResponse response, DataSourceQueryService service, DataSourceQueryToolService tools, CancellationToken ct) => Run(async () =>
        {
            var published = await service.PublishAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name,
                body.Version, request.Headers.IfMatch.FirstOrDefault(), ct);
            _ = await tools.EnsureGenericAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), ct);
            if (body.UpdateExposedTool)
            {
                var owner = await service.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name, ct);
                if ((await tools.ExposureAsync(owner.Value, ct)).Enabled)
                    await tools.SetExposureAsync(owner.Value, true, published.Version, ct);
            }
            response.Headers.ETag = published.ETag; return Results.Ok(published);
        }))
            .Produces<DataSourceQueryVersionResource>().RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        group.MapPost("/{name}/execute", (string name, string scopeRef, string? @namespace, string? version, DataSourceQueryExecutionRequest body,
            DataSourceQueryService service, CancellationToken ct) => Run(async () =>
        {
            var owner = await service.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name, ct);
            return Results.Ok(await service.ExecuteAsync(new()
            {
                Query = new(name, owner.Value.ScopeRef, owner.Value.Namespace),
                QueryUid = owner.Value.Uid,
                Version = version
            }, body, null, null, ct));
        })).Produces<DataSourceQueryExecutionResult>().RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        group.MapPost("/{name}/snapshots", (string name, string scopeRef, string? @namespace, string? version,
            DataSourceSnapshotSearch body, DataSourceQueryService service, CancellationToken ct) => Run(async () =>
        {
            var owner = (await service.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name, ct)).Value;
            return Results.Ok(await service.ListSnapshotsAsync(new()
            {
                Query = new(name, owner.ScopeRef, owner.Namespace),
                QueryUid = owner.Uid,
                Version = version
            }, body, ct));
        })).WithSummary("List authorized Snapshot members by publication time without reading their content")
            .Produces<System.Text.Json.JsonElement>().RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        group.MapPost("/{name}/tools", (string name, string scopeRef, string? @namespace, PublishDataSourceQueryToolRequest body,
            DataSourceQueryService service, DataSourceQueryToolService tools, CancellationToken ct) => Run(async () =>
        {
            var owner = await service.GetAsync(ResourceScopeRef.Parse(scopeRef), ResourceNamespace.Parse(@namespace), name, ct);
            return Results.Ok(await tools.PublishAsync(new() { Query = new(name, owner.Value.ScopeRef, owner.Value.Namespace), QueryUid = owner.Value.Uid }, body, ct));
        })).Produces<ResourceReference>().RequireAuthorization(AgentstrationPolicies.CanWriteResources);
    }

    private static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (DataSourceValidationException e)
        {
            return Problem(e.Code, e.Code.EndsWith("not_found", StringComparison.Ordinal) ? 404
            : e.Code.EndsWith("access_denied", StringComparison.Ordinal) ? 403 : 422);
        }
        catch (DataSourceAcquisitionException e) { return Problem(e.Code, 422); }
        catch (Agentstration.Tools.ToolDefinitionValidationException e) { return Problem(e.Code, 422); }
        catch (Agentstration.Tools.ToolSetValidationException e) { return Problem(e.Code, 422); }
        catch (StorageException e) { return Problem(e.Code, e.StatusCode); }
        catch (ResourceConcurrencyException) { return Problem("resource_version_conflict", 409); }
        catch (ResourceScopeAccessDeniedException) { return Problem("data_source_query_access_denied", 403); }
        catch (AuthorizationDeniedException) { return Problem("data_source_query_access_denied", 403); }
        catch (Exception e) when (e is FormatException or ArgumentException) { return Problem("data_source_query_invalid", 422); }
    }
    private static IResult Problem(string code, int status) => Results.Problem(statusCode: status, title: code,
        type: "https://agentstration.dev/problems/" + code, extensions: new Dictionary<string, object?> { ["code"] = code });
}
