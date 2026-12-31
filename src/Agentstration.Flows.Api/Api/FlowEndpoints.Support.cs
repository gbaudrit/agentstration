using System.Text.Json;
using Agentstration.Application.Work;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Security;
using Agentstration.Work;

namespace Agentstration.Web;

public static partial class FlowEndpoints
{
    private static async Task<StoredFlow> RequiredVisibleAsync(
        FlowId id,
        string? scopeRef,
        FlowService service,
        ICurrentRequestContext requestContext,
        CancellationToken token)
    {
        try
        {
            return await service.GetVisibleAsync(CurrentConsumerScope(requestContext), id, ParseScopeRef(scopeRef), token)
                ?? throw new FlowNotFoundException(id);
        }
        catch (FlowReferenceOutsideScopeException)
        {
            // An exact read must not expose a resource outside the consumer hierarchy.
            throw new FlowNotFoundException(id);
        }
    }

    private static WorkspaceId CurrentWorkspace(ICurrentRequestContext requestContext) => requestContext.AccessMode switch
    {
        ControlPlaneAccessMode.Workspace or ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.TenantAdministration =>
            new(requestContext.Current.WorkspaceId),
        _ => throw new FlowValidationException("flow_context_required", "A Flow operation requires an operational Workspace context.")
    };
    private static ResourceScopeRef CurrentConsumerScope(ICurrentRequestContext requestContext) => requestContext.AccessMode switch
    {
        ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
        ControlPlaneAccessMode.TenantAdministration or ControlPlaneAccessMode.Tenant =>
            ResourceScopeRef.Tenant(requestContext.Current.TenantId),
        ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(CurrentWorkspace(requestContext).Value),
        _ => throw new FlowValidationException("flow_context_required", "A Flow operation requires an explicit Console context.")
    };
    private static ResourceScopeRef? ParseScopeRef(string? value) => string.IsNullOrWhiteSpace(value) ? null : ResourceScopeRef.Parse(value);
    private static ResourceScopeRef RequestedOwnerScope(ResourceScopeRef? value, ICurrentRequestContext requestContext) => value ?? CurrentConsumerScope(requestContext);
    private static ResourceScopeRef RequestedOwnerScope(string? value, ICurrentRequestContext requestContext) => ParseScopeRef(value) ?? CurrentConsumerScope(requestContext);
    private static Task<T> WriteFlowAsync<T>(IResourceScopeOperations scopes, ResourceScopeRef scopeRef, Func<CancellationToken, Task<T>> operation, CancellationToken token) =>
        scopes.WriteAsync(FlowResourceKinds.Flow, scopeRef, AuthorizationPermissions.ResourcesWrite, operation, token);
    private static Task<T> DeleteFlowAsync<T>(IResourceScopeOperations scopes, ResourceScopeRef scopeRef, Func<CancellationToken, Task<T>> operation, CancellationToken token) =>
        scopes.WriteAsync(FlowResourceKinds.Flow, scopeRef, AuthorizationPermissions.ResourcesDelete, operation, token);

    private static FlowResponse ToResponse(FlowResource value) => new(value.Id.Value, value.Name, value.Description, value.Version, value.Enabled, value.ActiveVersion, value.Definition, value.Metadata, value.CreatedAt, value.UpdatedAt, value.Graph) { Metadata = value.ResourceMetadata, MetadataETag = value.MetadataETag, Uid = value.Uid, Namespace = value.Id.Namespace, ScopeRef = value.ScopeRef, DisplayName = value.DisplayName, Governance = value.Governance };

    private static FlowSummaryResponse ToSummary(FlowResource value) => new(value.Id.Value, value.Name, value.Description, value.Definition.Kind, value.Version, value.Enabled, value.ActiveVersion, value.UpdatedAt) { Metadata = value.ResourceMetadata, MetadataETag = value.MetadataETag, Namespace = value.Id.Namespace, ScopeRef = value.ScopeRef, DisplayName = value.DisplayName, Governance = value.Governance };

    private static FlowVersionResponse ToVersion(FlowVersion value, FlowResource owner)
    {
        if (value.FlowId != owner.Id || value.ScopeRef != owner.ScopeRef || (value.ResourceUid is { } uid && uid != owner.Uid))
            throw new FlowNotFoundException(value.FlowId);
        return new(value.FlowId.Value, value.Version, value.Description, value.Definition, value.Metadata, value.PublishedAt, value.Graph, value.DefinitionHash, value.ReleaseNotes, value.SchemaBindings) { Metadata = owner.ResourceMetadata, MetadataETag = owner.MetadataETag, Namespace = value.FlowId.Namespace, ScopeRef = value.ScopeRef, Governance = owner.Governance };
    }

    private static async Task<FlowDraftResponse> DraftResponseAsync(StoredFlowDraft draft, FlowDraftService service, CancellationToken token)
    {
        var owner = await service.GetOwnerExactAsync(draft.Value.ScopeRef ?? ResourceScopeRef.Workspace(draft.Value.WorkspaceId.Value), draft.Value.FlowId, token);
        return new(draft.Value, draft.ETag) { Metadata = owner.Value.ResourceMetadata, MetadataETag = owner.Value.MetadataETag };
    }

    private static FlowMetadataPatch? CreationMetadata(ResourceMetadata? metadata, string name, ResourceNamespace ns)
    {
        if (metadata is null) return null;
        if (metadata.Name != name || metadata.Namespace != ns)
            throw new FlowValidationException("flow_metadata_identity_mismatch", "The Flow identity must match its metadata.");
        if (metadata.Tags is null || metadata.Annotations is null)
            throw new FlowValidationException("invalid_flow_metadata", "Tags and annotations must be maps.");
        return new FlowMetadataPatch(metadata.Tags, metadata.Annotations);
    }

    private static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (ModelInputOverrideException exception)
        {
            return Results.Problem(statusCode: exception.Code == "model_input_override_denied" ? 403 : 400,
                title: exception.Code, detail: exception.Message,
                extensions: new Dictionary<string, object?> { ["code"] = exception.Code });
        }
        catch (FlowNotFoundException exception) { return Results.Problem(statusCode: 404, title: "flow_not_found", detail: exception.Message); }
        catch (FlowRunNotFoundException exception) { return Results.Problem(statusCode: 404, title: "flow_run_not_found", detail: exception.Message); }
        catch (FlowRunNotTerminalException exception) { return Results.Problem(statusCode: 409, title: "flow_run_not_terminal", detail: exception.Message); }
        catch (InputRequestAlreadyResolvedException exception) { return Results.Problem(statusCode: 409, title: "input_request_already_resolved", detail: exception.Message); }
        catch (FlowValidationException exception) when (exception.Code == "flow_metadata_conflict") { return Results.Problem(statusCode: 412, title: exception.Code, detail: exception.Message); }
        catch (FlowConcurrencyException exception) { return Results.Problem(statusCode: 412, title: "precondition_failed", detail: exception.Message); }
        catch (ResourceGovernanceViolationException exception) { return Results.Problem(statusCode: 409, title: exception.Code, detail: exception.Message); }
        catch (FlowReferenceOutsideScopeException exception) { return Results.Problem(statusCode: 400, title: "flow_reference_outside_scope", detail: exception.Message); }
        catch (FlowReferenceAmbiguousException exception) { return Results.Problem(statusCode: 400, title: "flow_reference_ambiguous", detail: exception.Message); }
        catch (ResourceScopeAccessDeniedException exception) { return Results.Problem(statusCode: 403, title: "resource_scope_access_denied", detail: exception.Message); }
        catch (ResourceScopePolicyException exception) { return Results.Problem(statusCode: 422, title: "resource_scope_invalid", detail: exception.Message); }
        catch (FlowValidationException exception) when (exception.Code == "flow_version_already_published") { return Results.Problem(statusCode: 409, title: exception.Code, detail: exception.Message); }
        catch (FlowValidationException exception) when (exception.Code == "flow_run_in_use_by_knowledge_snapshot") { return Results.Problem(statusCode: 409, title: exception.Code, detail: exception.Message); }
        catch (FlowValidationException exception)
        {
            return Results.Problem(statusCode: exception.ContractFailure is null ? 400 : 422, title: exception.Code, detail: exception.Message,
            extensions: exception.ContractFailure is null ? null : new Dictionary<string, object?> { ["contractFailure"] = exception.ContractFailure });
        }
        catch (Agentstration.Schemas.DataContractException exception)
        {
            return Results.Problem(statusCode: 422, title: exception.Code, detail: exception.Message,
            extensions: new Dictionary<string, object?> { ["contractFailure"] = exception.Failure });
        }
        catch (WorkValidationException exception) when (exception.Code == "flow_invocation_idempotency_conflict") { return Results.Problem(statusCode: 409, title: exception.Code, detail: exception.Message); }
        catch (WorkValidationException exception) { return Results.Problem(statusCode: 400, title: exception.Code, detail: exception.Message); }
        catch (ArgumentException exception) { return Results.Problem(statusCode: 400, title: "validation_failed", detail: exception.Message); }
    }

    private static string RequiredIfMatch(HttpRequest request) => request.Headers.IfMatch.FirstOrDefault()
        ?? throw new FlowValidationException("if_match_required", "Saving a Flow Draft requires an If-Match ETag.");
}
