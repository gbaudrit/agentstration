using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Security;

namespace Agentstration.Web;

public static partial class FlowEndpoints
{
    private static Task<IResult> CreateAsync(CreateFlowRequest body, HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var ownerScope = RequestedOwnerScope(body.ScopeRef, requestContext);
        var stored = await WriteFlowAsync(scopes, ownerScope, operationToken => service.CreateExactAsync(ownerScope, new CreateFlowCommand(body.Name, body.Description, body.Version, body.Enabled, body.Definition, body.Configuration, DisplayName: body.DisplayName) { DescriptiveMetadata = CreationMetadata(body.Metadata, body.Name, body.Namespace) }, body.Namespace, operationToken), token);
        response.Headers.ETag = stored.ETag;
        response.Headers.Location = $"/api/flows/{stored.Value.Id}";
        return Results.Json(ToResponse(stored.Value), statusCode: StatusCodes.Status201Created);
    });

    private static Task<IResult> CreateNamespacedAsync(string @namespace, CreateFlowRequest body, HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var parsed = ResourceNamespace.Parse(@namespace);
        if (body.Namespace != parsed) throw new FlowValidationException("route_namespace_mismatch", "The Flow namespace must match the route namespace.");
        var ownerScope = RequestedOwnerScope(body.ScopeRef, requestContext);
        var stored = await WriteFlowAsync(scopes, ownerScope, operationToken => service.CreateExactAsync(ownerScope, new CreateFlowCommand(body.Name, body.Description, body.Version, body.Enabled, body.Definition, body.Configuration, DisplayName: body.DisplayName) { DescriptiveMetadata = CreationMetadata(body.Metadata, body.Name, parsed) }, parsed, operationToken), token);
        response.Headers.ETag = stored.ETag;
        response.Headers.Location = $"/api/namespaces/{parsed.Value}/flows/{stored.Value.Id.Value}";
        return Results.Json(ToResponse(stored.Value), statusCode: StatusCodes.Status201Created);
    });

    private static Task<IResult> UpdateMetadataAsync(string id, string? scopeRef, FlowMetadataPatch body, HttpRequest request,
        HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext context, CancellationToken token) =>
        UpdateMetadataCoreAsync(() => new FlowId(id), scopeRef, body, request, response, service, scopes, context, token);

    private static Task<IResult> UpdateNamespacedMetadataAsync(string @namespace, string id, string? scopeRef, FlowMetadataPatch body,
        HttpRequest request, HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext context, CancellationToken token) =>
        UpdateMetadataCoreAsync(() => NamespacedFlowId(@namespace, id), scopeRef, body, request, response, service, scopes, context, token);

    private static Task<IResult> UpdateMetadataCoreAsync(Func<FlowId> resolve, string? scopeRef, FlowMetadataPatch body,
        HttpRequest request, HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext context, CancellationToken token) => ExecuteAsync(async () =>
    {
        var ownerScope = RequestedOwnerScope(scopeRef, context);
        var flowId = resolve();
        var expected = request.Headers.IfMatch.FirstOrDefault()
            ?? throw new FlowValidationException("if_match_required", "Saving Flow metadata requires its If-Match ETag.");
        var stored = await WriteFlowAsync(scopes, ownerScope, operationToken =>
            service.UpdateMetadataExactAsync(ownerScope, flowId, body, expected, operationToken), token);
        response.Headers.ETag = stored.Value.MetadataETag;
        return Results.Ok(ToResponse(stored.Value));
    });

    private static Task<IResult> GetNamespacedAsync(string @namespace, string id, string? scopeRef, HttpResponse response, FlowService service, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var flowId = new FlowId(id, ResourceNamespace.Parse(@namespace));
        var stored = await RequiredVisibleAsync(flowId, scopeRef, service, requestContext, token);
        response.Headers.ETag = stored.ETag;
        return Results.Ok(ToResponse(stored.Value));
    });

    private static Task<IResult> UpdateNamespacedAsync(string @namespace, string id, string? scopeRef, UpdateFlowRequest body, HttpRequest request, HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var flowId = new FlowId(id, ResourceNamespace.Parse(@namespace));
        var ownerScope = RequestedOwnerScope(scopeRef, requestContext);
        var stored = await WriteFlowAsync(scopes, ownerScope, async operationToken =>
        {
            var current = await service.GetExactAsync(ownerScope, flowId, operationToken) ?? throw new FlowNotFoundException(flowId);
            return await service.UpdateExactAsync(ownerScope, flowId, new UpdateFlowCommand(body.Description, body.Version, body.Enabled, body.Definition, body.Configuration ?? current.Value.Metadata, DisplayName: body.DisplayName) { ExpectedMetadataETag = body.ExpectedMetadataETag }, body.ExpectedMetadataETag is null ? request.Headers.IfMatch.FirstOrDefault() ?? current.ETag : RequiredIfMatch(request), operationToken);
        }, token);
        response.Headers.ETag = stored.ETag;
        return Results.Ok(ToResponse(stored.Value));
    });

    private static Task<IResult> DeleteNamespacedAsync(string @namespace, string id, string? scopeRef, bool? deleteSystemManaged, HttpRequest request, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var ownerScope = RequestedOwnerScope(scopeRef, requestContext);
        await DeleteFlowAsync(scopes, ownerScope, async operationToken =>
        {
            await service.DeleteExactAsync(ownerScope, new FlowId(id, ResourceNamespace.Parse(@namespace)), request.Headers.IfMatch.FirstOrDefault(), deleteSystemManaged is true, operationToken);
            return true;
        }, token);
        return Results.NoContent();
    });

    private static Task<IResult> GetNamespacedVersionAsync(string @namespace, string id, string version, string? scopeRef, HttpResponse response, FlowService service, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var flowId = new FlowId(id, ResourceNamespace.Parse(@namespace));
        var flow = await RequiredVisibleAsync(flowId, scopeRef, service, requestContext, token);
        var stored = await service.GetVersionExactAsync(flow.Value.ScopeRef, flowId, version, token) ?? throw new FlowNotFoundException(flowId);
        response.Headers.ETag = stored.ETag;
        return Results.Ok(ToVersion(stored.Value, flow.Value));
    });

    private static Task<IResult> CreateNamespacedVersionAsync(string @namespace, string id, string? scopeRef, CreateFlowVersionRequest body, HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var flowId = new FlowId(id, ResourceNamespace.Parse(@namespace));
        var ownerScope = RequestedOwnerScope(scopeRef, requestContext);
        var stored = await WriteFlowAsync(scopes, ownerScope, operationToken => service.PublishVersionExactAsync(ownerScope, flowId, body.Version, body.Activate, operationToken), token);
        response.Headers.ETag = stored.ETag;
        response.Headers.Location = $"/api/namespaces/{flowId.Namespace.Value}/flows/{id}/versions/{body.Version}";
        return Results.Json(ToVersion(stored.Value, (await service.GetExactAsync(ownerScope, stored.Value.FlowId, token) ?? throw new FlowNotFoundException(stored.Value.FlowId)).Value), statusCode: StatusCodes.Status201Created);
    });

    private static Task<IResult> ListAsync(bool? allNamespaces, int? skip, int? top, FlowService service, ICurrentRequestContext requestContext, CancellationToken token) =>
        ListCoreAsync(allNamespaces is true ? null : ResourceNamespace.Default, skip, top, service, requestContext, token);

    private static Task<IResult> ListNamespacedAsync(string @namespace, int? skip, int? top, FlowService service, ICurrentRequestContext requestContext, CancellationToken token) =>
        ListCoreAsync(ResourceNamespace.Parse(@namespace), skip, top, service, requestContext, token);

    private static Task<IResult> ListCoreAsync(ResourceNamespace? @namespace, int? skip, int? top, FlowService service, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var actualSkip = Math.Max(0, skip ?? 0);
        var actualTop = Math.Clamp(top ?? 50, 1, 200);
        var page = @namespace is null
            ? await service.ListVisibleAsync(CurrentConsumerScope(requestContext), null, actualSkip, actualTop, token)
            : await service.ListVisibleAsync(CurrentConsumerScope(requestContext), @namespace.Value, actualSkip, actualTop, token);
        var prefix = @namespace is null
            ? "/api/flows?allNamespaces=true&"
            : @namespace.Value.IsDefault
                ? "/api/flows?"
                : $"/api/namespaces/{@namespace.Value.Value}/flows?";
        var next = page.HasMore ? $"{prefix}skip={actualSkip + actualTop}&top={actualTop}" : null;
        var publications = await service.ListCataloguePublicationsAsync(page.Items.Select(item => item.Value).ToArray(), token);
        return Results.Ok(new FlowPageResponse(page.Items.Select(item =>
        {
            var publication = publications[(item.Value.ScopeRef, item.Value.Id)];
            return ToSummary(item.Value) with { ActiveVersion = publication.ActiveVersion, PublishedVersion = publication.PreferredVersion };
        }).ToArray(), next));
    });

    private static Task<IResult> GetAsync(string id, string? scopeRef, HttpResponse response, FlowService service, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var stored = await RequiredVisibleAsync(new FlowId(id), scopeRef, service, requestContext, token);
        response.Headers.ETag = stored.ETag;
        return Results.Ok(ToResponse(stored.Value));
    });

    private static Task<IResult> UpdateAsync(string id, string? scopeRef, UpdateFlowRequest body, HttpRequest request, HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var flowId = new FlowId(id);
        var ownerScope = RequestedOwnerScope(scopeRef, requestContext);
        var stored = await WriteFlowAsync(scopes, ownerScope, async operationToken =>
        {
            var current = await service.GetExactAsync(ownerScope, flowId, operationToken) ?? throw new FlowNotFoundException(flowId);
            return await service.UpdateExactAsync(ownerScope, flowId, new UpdateFlowCommand(body.Description, body.Version, body.Enabled, body.Definition, body.Configuration ?? current.Value.Metadata, DisplayName: body.DisplayName) { ExpectedMetadataETag = body.ExpectedMetadataETag }, body.ExpectedMetadataETag is null ? request.Headers.IfMatch.FirstOrDefault() ?? current.ETag : RequiredIfMatch(request), operationToken);
        }, token);
        response.Headers.ETag = stored.ETag;
        return Results.Ok(ToResponse(stored.Value));
    });

    private static Task<IResult> DeleteAsync(string id, string? scopeRef, bool? deleteSystemManaged, HttpRequest request, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var ownerScope = RequestedOwnerScope(scopeRef, requestContext);
        await DeleteFlowAsync(scopes, ownerScope, async operationToken =>
        {
            await service.DeleteExactAsync(ownerScope, new FlowId(id), request.Headers.IfMatch.FirstOrDefault(), deleteSystemManaged is true, operationToken);
            return true;
        }, token);
        return Results.NoContent();
    });

    private static Task<IResult> CreateVersionAsync(string id, string? scopeRef, CreateFlowVersionRequest body, HttpResponse response, FlowService service, IResourceScopeOperations scopes, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var ownerScope = RequestedOwnerScope(scopeRef, requestContext);
        var stored = await WriteFlowAsync(scopes, ownerScope, operationToken => service.PublishVersionExactAsync(ownerScope, new FlowId(id), body.Version, body.Activate, operationToken), token);
        response.Headers.ETag = stored.ETag;
        response.Headers.Location = $"/api/flows/{id}/versions/{body.Version}";
        return Results.Json(ToVersion(stored.Value, (await service.GetExactAsync(ownerScope, stored.Value.FlowId, token) ?? throw new FlowNotFoundException(stored.Value.FlowId)).Value), statusCode: StatusCodes.Status201Created);
    });

    private static Task<IResult> GetVersionAsync(string id, string version, string? scopeRef, HttpResponse response, FlowService service, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var flowId = new FlowId(id);
        var flow = await RequiredVisibleAsync(flowId, scopeRef, service, requestContext, token);
        var stored = await service.GetVersionExactAsync(flow.Value.ScopeRef, flowId, version, token) ?? throw new FlowNotFoundException(new FlowId($"{id}:{version}"));
        response.Headers.ETag = stored.ETag;
        return Results.Ok(ToVersion(stored.Value, flow.Value));
    });

    private static Task<IResult> ListVersionsAsync(string id, string? scopeRef, bool? selectable,
        FlowService service, ICurrentRequestContext requestContext, CancellationToken token) =>
        ListVersionsCoreAsync(ResourceNamespace.Default.Value, id, scopeRef, selectable, service, requestContext, token);

    private static Task<IResult> ListNamespacedVersionsAsync(string @namespace, string id, string? scopeRef, bool? selectable,
        FlowService service, ICurrentRequestContext requestContext, CancellationToken token) =>
        ListVersionsCoreAsync(@namespace, id, scopeRef, selectable, service, requestContext, token);

    private static Task<IResult> ListVersionsCoreAsync(string @namespace, string id, string? scopeRef, bool? selectable,
        FlowService service, ICurrentRequestContext requestContext, CancellationToken token) => ExecuteAsync(async () =>
    {
        var flowId = new FlowId(id, ResourceNamespace.Parse(@namespace));
        var flow = await RequiredVisibleAsync(flowId, scopeRef, service, requestContext, token);
        var versions = selectable is false
            ? await service.ListVersionsExactAsync(flow.Value.ScopeRef, flowId, token)
            : await service.ListCatalogueVersionsAsync(flow.Value, token);
        return Results.Ok(versions.Select(item => ToVersion(item.Value, flow.Value)));
    });
}
