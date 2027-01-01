using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed partial class FlowService
{
    public async Task<StoredFlow> UpdateMetadataExactAsync(ResourceScopeRef scopeRef, FlowId id, FlowMetadataPatch patch,
        string expectedMetadataETag, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var current = await repository.GetExactAsync(scopeRef, id, cancellationToken) ?? throw new FlowNotFoundException(id);
        await EnsureEditorAsync(current.Value, cancellationToken);
        RequireMetadataRevision(current.Value, expectedMetadataETag);
        if (patch.IsEmpty) return current;

        var updated = current.Value with { ResourceMetadata = patch.Apply(current.Value.ResourceMetadata) };
        var stored = await repository.UpdateMetadataAsync(updated, expectedMetadataETag, cancellationToken);
        await AuditReconciliationAsync(current.Value.Governance, cancellationToken);
        return stored;
    }

    internal async Task EnsureEditorAsync(FlowResource resource, CancellationToken cancellationToken)
    {
        await EnsureManagerAsync(resource, cancellationToken);
        // Reconciliations may not take over a user-owned Flow through a metadata or draft operation.
        _ = ResourceGovernanceEnforcement.PrepareUpdate(resource.Governance, ResourceGovernance.User,
            effectiveGovernanceContext.CurrentFor(FlowAddress(resource)));
    }

    internal static void RequireMetadataRevision(FlowResource current, string? expected)
    {
        if (string.IsNullOrWhiteSpace(expected) || current.MetadataETag != expected)
            throw new FlowValidationException("flow_metadata_conflict", "The descriptive metadata of the Flow has changed.");
    }

    private static bool SameConfiguration(FlowResource current, FlowResource next) =>
        current.Description == next.Description && current.Version == next.Version && current.Enabled == next.Enabled
        && current.DisplayName == next.DisplayName && current.Governance == next.Governance
        && current.Metadata.Count == next.Metadata.Count
        && current.Metadata.All(entry => next.Metadata.TryGetValue(entry.Key, out var value) && entry.Value == value)
        && JsonSerializer.Serialize(current.Definition, JsonOptions) == JsonSerializer.Serialize(next.Definition, JsonOptions)
        && JsonSerializer.Serialize(current.Graph, JsonOptions) == JsonSerializer.Serialize(next.Graph, JsonOptions);
}
