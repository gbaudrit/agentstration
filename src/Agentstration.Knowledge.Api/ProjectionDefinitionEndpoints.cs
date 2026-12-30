using Agentstration.Api.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Web.Security;
using Microsoft.AspNetCore.Mvc;

namespace Agentstration.Knowledge.Api.Internal;

internal static class ProjectionDefinitionEndpoints
{
    private const string ProblemBase = "https://agentstration.dev/problems/";

    public static void Map(RouteGroupBuilder sources)
    {
        sources.MapGet("/", ListAsync)
            .Produces<PagedResponse<ProjectionResource>>()
            .WithSummary("List Projections")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        sources.MapGet("/{name}", GetAsync)
            .WithSummary("Get a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        sources.MapGet("/{name}/readiness", GetReadinessAsync)
            .WithSummary("Inspect Projection readiness")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        sources.MapGet("/{name}/tool-proposal", (string name, string? @namespace, string? scopeRef,
            KnowledgeSourceToolExposureService service, CancellationToken ct) => ExecuteAsync(async () =>
                Results.Ok(await service.ProposeAsync(new(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef)), ct))))
            .Produces<KnowledgeSourceToolProposal>()
            .WithSummary("Inspect current Tool proposals without publishing or reading content")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        sources.MapGet("/{name}/tool-exposure", GetToolExposureAsync)
            .Produces<KnowledgeSourceToolExposureResource>()
            .WithSummary("Get a Projection Tool exposure")
            .RequireAuthorization(AgentstrationPolicies.CanReadResources);
        sources.MapPost("/", CreateAsync)
            .WithSummary("Create a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        sources.MapPut("/{name}", PutAsync)
            .WithSummary("Update a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        sources.MapPut("/{name}/enabled", SetEnabledAsync)
            .WithSummary("Enable or disable a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        sources.MapPost("/{name}/tool-exposure", PublishToolExposureAsync)
            .Produces<KnowledgeSourceToolExposureResource>(StatusCodes.Status201Created)
            .WithSummary("Publish source-specific Tools and a ToolSet for a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources);
        sources.MapDelete("/{name}", DeleteAsync)
            .WithSummary("Delete a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanDeleteResources);
    }

    private static Task<IResult> ListAsync(
        int? skip,
        int? take,
        HttpRequest request,
        ProjectionManagementService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var offset = skip ?? 0;
            var limit = take ?? 50;
            if (offset < 0 || limit is < 1 or > 100)
                throw new KnowledgeSourceValidationException("projection_page_invalid", "The requested Projection page is invalid.");
            var items = await service.ListAsync(offset, limit + 1, cancellationToken);
            var next = items.Count > limit ? $"{request.Path}?skip={checked(offset + limit)}&take={limit}" : null;
            return Results.Ok(new PagedResponse<ProjectionResource>(items.Take(limit).Select(item => item.Value).ToArray(), next));
        });

    private static Task<IResult> GetAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        HttpResponse response,
        ProjectionCompositionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var id = new ProjectionId(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef));
            var stored = await service.GetAsync(id, cancellationToken) ?? throw new KnowledgeSourceNotFoundException(id);
            return Resource(stored, response, 200);
        });

    private static Task<IResult> GetReadinessAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        ProjectionCompositionService service,
        ICurrentRequestContext context,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var id = new ProjectionId(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef));
            return Results.Ok(context.AccessMode is ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.TenantAdministration
                ? await service.GetReadinessAsync(id, cancellationToken)
                : await service.GetReadinessForUseAsync(id, ResourceScopeRef.Workspace(context.Current.WorkspaceId), cancellationToken));
        });

    private static Task<IResult> GetToolExposureAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        HttpResponse response,
        KnowledgeSourceToolExposureService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var id = new ProjectionId(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef));
            var stored = await service.GetAsync(id, cancellationToken)
                ?? throw new KnowledgeSourceValidationException("knowledge_source_tool_exposure_not_found", $"Projection '{id}' has no Tool exposure.");
            return Resource(stored, response, 200);
        });

    private static Task<IResult> CreateAsync(
        CreateProjectionRequest body,
        HttpResponse response,
        ProjectionCompositionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var ns = body.Namespace ?? ResourceNamespace.Default;
            var stored = await service.CreateAsync(new ProjectionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeResourceKinds.Projection,
                Metadata = new ResourceMetadata { Name = body.Name, Namespace = ns },
                ScopeRef = body.ScopeRef,
                Definition = body.Definition
            }, cancellationToken);
            response.Headers.Location = Path(stored.Value);
            return Resource(stored, response, 201);
        });

    private static Task<IResult> PutAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        bool? rebindDependencies,
        ProjectionDefinition body,
        HttpRequest request,
        HttpResponse response,
        ProjectionCompositionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var id = new ProjectionId(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef));
            var stored = id.ScopeRef is { } exact
                ? await service.PutExactAsync(exact, id, body, request.Headers.IfMatch.FirstOrDefault(), cancellationToken, rebindDependencies == true)
                : await service.PutAsync(id, body, request.Headers.IfMatch.FirstOrDefault(), cancellationToken, rebindDependencies == true);
            return Resource(stored, response, 200);
        });

    private static Task<IResult> SetEnabledAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        SetKnowledgeSourceEnabledRequest body,
        HttpRequest request,
        HttpResponse response,
        ProjectionCompositionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () => Resource(
            await service.SetEnabledAsync(new(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef)), body.Enabled,
                request.Headers.IfMatch.FirstOrDefault(), cancellationToken), response, 200));

    private static Task<IResult> PublishToolExposureAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        PublishKnowledgeSourceToolExposureRequest body,
        HttpResponse response,
        KnowledgeSourceToolExposureService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () => Resource(
            await service.PublishAsync(new(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef)), body.Version,
                body.RequiresApproval, cancellationToken, body.ProposalDigest), response, 201));

    private static Task<IResult> DeleteAsync(
        string name,
        string? @namespace,
        string? scopeRef,
        HttpRequest request,
        ProjectionCompositionService service,
        CancellationToken cancellationToken) => ExecuteAsync(async () =>
        {
            var id = new ProjectionId(name, ResourceNamespace.Parse(@namespace), ParseScope(scopeRef));
            if (id.ScopeRef is { } exact)
                await service.DeleteExactAsync(exact, id, request.Headers.IfMatch.FirstOrDefault(), cancellationToken);
            else
                await service.DeleteAsync(id, request.Headers.IfMatch.FirstOrDefault(), cancellationToken);
            return Results.NoContent();
        });

    private static IResult Resource<T>(StoredResource<T> stored, HttpResponse response, int status) where T : Resource
    {
        response.Headers.ETag = stored.ETag;
        return Results.Json(stored.Value, statusCode: status);
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (KnowledgeSourceNotFoundException exception)
        { return Problem("knowledge-source-not-found", "Projection not found", 404, exception.Message); }
        catch (ResourceConcurrencyException exception)
        { return Problem("resource-version-conflict", "Resource version conflict", 409, exception.Message); }
        catch (ResourceScopeAccessDeniedException exception)
        { return Problem("resource-scope-access-denied", "Resource scope access denied", 403, exception.Message); }
        catch (KnowledgeSourceValidationException exception)
        {
            var status = exception.Code is "knowledge_source_in_use_by_snapshot" or "knowledge_tool_proposal_stale" ? 409 : 422;
            return Problem(exception.Code, "Invalid Projection", status, exception.Message);
        }
        catch (ToolDefinitionValidationException exception)
        { return Problem(exception.Code, "Invalid Projection Tool exposure", 422, exception.Message); }
        catch (ToolSetValidationException exception)
        { return Problem(exception.Code, "Invalid Projection Tool exposure", 422, exception.Message); }
        catch (Exception exception) when (exception is ResourceScopePolicyException
            or ResourceReferenceAmbiguousException or ResourceReferenceOutsideScopeException)
        { return Problem("knowledge-source-scope-invalid", "Invalid Projection scope", 422, exception.Message); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException)
        { return Problem("knowledge-source-operation-invalid", "Invalid Projection operation", 422, exception.Message); }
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

    private static string Path(ProjectionResource value) =>
        $"/api/projections/{Uri.EscapeDataString(value.Name)}?namespace={Uri.EscapeDataString(value.Namespace.Value)}"
        + $"&scopeRef={Uri.EscapeDataString(value.ScopeRef!.Value.Value)}";
}
