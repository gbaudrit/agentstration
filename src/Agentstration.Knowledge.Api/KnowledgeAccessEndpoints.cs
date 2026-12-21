using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Security;

namespace Agentstration.Knowledge.Api.Internal;

internal static class KnowledgeAccessEndpoints
{
    public static void Map(RouteGroupBuilder sources)
    {
        sources.MapPost("/{name}/content/describe", (string name, string? @namespace, string? scopeRef,
            KnowledgeDescribeRequest body, KnowledgeAccessService service, CancellationToken ct) => ExecuteAsync(async () =>
                Results.Ok(await service.DescribeAsync(Id(name, @namespace, scopeRef), body, ct))))
            .Produces<KnowledgeStructureDescription>()
            .WithSummary("Describe the available contents and operations of a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        sources.MapGet("/{name}/content/document-capabilities", (string name, string? @namespace, string? scopeRef,
            string? snapshotId, string? bindingName, Guid? dataSourceUid, string? publicationId,
            KnowledgeAccessService service, CancellationToken ct) => ExecuteAsync(async () =>
            {
                if ((bindingName is null) != (dataSourceUid is null))
                    return Problem("knowledge_contribution_invalid");
                var contribution = bindingName is null ? null : new KnowledgeContributionSelection(bindingName, dataSourceUid!.Value);
                return Results.Ok(await service.DescribeDocumentsAsync(Id(name, @namespace, scopeRef),
                    snapshotId, ct, contribution, publicationId));
            }))
            .Produces<StorageDocumentDescription>()
            .WithSummary("Describe the document capabilities of a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        sources.MapPost("/{name}/content/query-documents", (string name, string? @namespace, string? scopeRef,
            KnowledgeDocumentQueryRequest body, KnowledgeAccessService service, CancellationToken ct) => ExecuteAsync(async () =>
                Content(await service.QueryDocumentsAsync(Id(name, @namespace, scopeRef), body, ct))))
            .Produces<KnowledgeAccessResult>()
            .Produces<KnowledgeAccessResult>(StatusCodes.Status202Accepted)
            .WithSummary("Query the documents published by a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        sources.MapPost("/{name}/content/read", (string name, string? @namespace, string? scopeRef,
            KnowledgeReadRequest body, KnowledgeAccessService service, CancellationToken ct) => ExecuteAsync(async () =>
                Content(await service.ReadAsync(Id(name, @namespace, scopeRef), body, ct))))
            .Produces<KnowledgeAccessResult>()
            .Produces<KnowledgeAccessResult>(StatusCodes.Status202Accepted)
            .WithSummary("Read the content published by a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        sources.MapPost("/{name}/content/search-regex", (string name, string? @namespace, string? scopeRef,
            KnowledgeRegexRequest body, KnowledgeAccessService service, CancellationToken ct) => ExecuteAsync(async () =>
                Content(await service.SearchRegexAsync(Id(name, @namespace, scopeRef), body, ct))))
            .Produces<KnowledgeAccessResult>()
            .Produces<KnowledgeAccessResult>(StatusCodes.Status202Accepted)
            .WithSummary("Search the content published by a Projection")
            .RequireAuthorization(AgentstrationPolicies.CanExecuteRuns);
        sources.MapPost("/{name}/content/status", (string name, string? @namespace, string? scopeRef,
            KnowledgeStatusRequest body, KnowledgeAccessService service, CancellationToken ct) => ExecuteAsync(async () =>
                Results.Ok(await service.GetStatusAsync(Id(name, @namespace, scopeRef), body, ct))))
            .Produces<KnowledgeAccessStatus>()
            .WithSummary("Inspect recorded Knowledge status without checking physical content or starting preparation")
            .RequireAuthorization(AgentstrationPolicies.CanReadRuns);
    }
    private static ProjectionId Id(string name, string? ns, string? scope) => new(name,
        ResourceNamespace.Parse(ns), string.IsNullOrWhiteSpace(scope) ? null : ResourceScopeRef.Parse(scope));
    private static IResult Content(KnowledgeAccessResult result) => Results.Json(result, statusCode: result.State == "preparing" ? 202 : 200);
    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (KnowledgeAccessException exception) { return Problem(exception.Code, detail: exception.IsPublicDiagnostic ? exception.Message : null); }
        catch (KnowledgeSnapshotException exception) { return Problem(exception.Code); }
        catch (KnowledgeSourceValidationException exception) { return Problem(exception.Code); }
        catch (KnowledgeProjectionException exception) { return Problem(exception.Code); }
        catch (StorageException exception) { return Problem(exception.Code); }
        catch (ResourceScopeAccessDeniedException) { return Problem("resource-scope-access-denied", 403); }
        catch (KnowledgeSourceNotFoundException) { return Problem("knowledge_access_source_not_found", 404); }
        catch (Exception exception) when (exception is ArgumentException or FormatException)
        { return Problem("knowledge_access_request_invalid"); }
    }
    private static IResult Problem(string code, int status = 422, string? detail = null) => Results.Problem(
        type: "https://agentstration.dev/problems/" + code, title: "Knowledge content access failed",
        statusCode: status, detail: detail ?? "The Knowledge content operation is unavailable or invalid.");
}
