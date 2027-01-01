using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.FlowDesigner.Backend;

public sealed record FlowDesignerTarget(ResourceNamespace Namespace, string ResourceId, ResourceScopeRef? ScopeRef = null, string? PublishedVersion = null);

public sealed record FlowDesignerResource(FlowId FlowId, string DisplayName, string? Description, IReadOnlyDictionary<string, string> Configuration, FlowGraphDefinition Definition, long? DraftRevision = null)
{
    public ResourceScopeRef? ScopeRef { get; init; }
    public ResourceMetadata Metadata { get; init; } = new();
}

public sealed record FlowDesignerLoadResult(FlowDesignerResource Resource, string Source, string? ETag = null, string? PublishedVersion = null)
{
    public bool IsReadOnly => PublishedVersion is not null;

    public static FlowDesignerLoadResult FromDraft(FlowDraftResponse response, string source) => new(
        new(response.Value.FlowId, response.Value.DisplayName, response.Value.Description, response.Value.Configuration, response.Value.Definition, response.Value.Revision)
        {
            ScopeRef = response.Value.ScopeRef,
            Metadata = response.Metadata
        },
        source,
        response.ETag);
}

public sealed class FlowDesignerVersionAlreadyPublishedException(string version, Exception innerException)
    : Exception($"Flow version '{version}' is already published.", innerException)
{
    public string Version { get; } = version;
}

public sealed class FlowDesignerDraftInvalidException(Exception innerException)
    : Exception("The Flow draft failed validation.", innerException);

public interface IFlowDesignerBackend
{
    Task<FlowDesignerLoadResult> LoadAsync(FlowDesignerTarget target, CancellationToken cancellationToken);
    Task<FlowSourceResponse> GetSourceAsync(FlowDesignerTarget target, CancellationToken cancellationToken);
    Task<FlowDraftResponse> SaveDraftAsync(FlowDesignerTarget target, UpdateFlowDraftRequest request, string etag, CancellationToken cancellationToken);
    Task<FlowDraftResponse> ReplaceSourceAsync(FlowDesignerTarget target, ReplaceFlowSourceRequest request, string etag, CancellationToken cancellationToken);
    Task<FlowValidationResponse> ValidateAsync(FlowDesignerTarget target, CancellationToken cancellationToken);
    Task<FlowVersionResponse> PublishAsync(FlowDesignerTarget target, PublishFlowDraftRequest request, CancellationToken cancellationToken);
    Task<FlowRun> RunDraftAsync(FlowDesignerTarget target, CreateFlowRunRequest request, CancellationToken cancellationToken);
}
