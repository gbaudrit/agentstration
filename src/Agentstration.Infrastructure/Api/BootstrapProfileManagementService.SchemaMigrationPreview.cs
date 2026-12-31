using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private const string DatasetOutputSchemaField = "definition.dataset.outputSchema";

    private static void ValidateSchemaMigrationSelection(BootstrapSchemaMigrationRequest request, ResourceScopeRef owner,
        string? successorVersion)
    {
        if (successorVersion is null || request.PreviousPublication is not { Address.Kind: SchemaResourceKinds.SchemaVersion, Version: { } version } previous
            || request.Consumer is not { Address.Kind: DataSourceResourceKinds.DataSource, Version: null } consumer
            || previous.Uid == Guid.Empty || previous.Address.ScopeRef != owner || string.IsNullOrWhiteSpace(previous.Address.Name)
            || string.IsNullOrWhiteSpace(version) || version.Length > 128
            || consumer.Uid == Guid.Empty || consumer.Address.ScopeRef != owner || string.IsNullOrWhiteSpace(consumer.Address.Name))
            throw new DeclarativeBootstrapException("bootstrap_replacement_schema_migration_selection_invalid");
    }

    private async Task<BootstrapSchemaMigrationPreview> PreviewSchemaMigrationAsync(ResourceLifecycleTarget predecessor,
        BootstrapSchemaMigrationRequest request, BootstrapResourceDocument manifest, BootstrapSchemaPublicationApproval successor,
        CancellationToken cancellationToken)
    {
        var proposed = WorkspaceBootstrapResource.Parse<SchemaResource>(manifest);
        var proposedHash = SchemaManagementService.DefinitionHash(proposed);
        var proposedAddress = new ScopedResourceAddress(successor.Draft.ScopeRef, successor.Draft.Namespace, SchemaResourceKinds.SchemaVersion,
            SchemaManagementService.VersionResourceName(successor.Draft.Name, successor.Version));
        var preview = new BootstrapSchemaMigrationPreview(request, BootstrapSchemaMigrationStatus.Unverified,
            proposedAddress, successor.Version, proposedHash, null, null, null, []);
        if (lifecycleImpact is null) return preview;

        try
        {
            var previous = await ReadUnlistTargetAsync(request.PreviousPublication, cancellationToken);
            if (previous.Schema is not { Owner: var schema, Generation: var generation }
                || schema != new SystemGraphIdentity(predecessor.Uid, predecessor.Address.ScopeRef, predecessor.Address.Namespace,
                    predecessor.Address.Kind, predecessor.Address.Name))
                return preview;
            var published = await store.GetExactAsync<SchemaVersionResource>(request.PreviousPublication.Address, cancellationToken);
            if (published is null || published.Value.Uid != previous.Revision.Uid || published.ETag != previous.Revision.ETag
                || published.Value.Format != SchemaFormatIds.JsonSchema
                || published.Value.Content.ValueKind == JsonValueKind.Undefined
                || published.Value.Dialect is { } dialect && dialect != BuiltinJsonSchemaFormatHandler.Draft202012
                || published.Value.DefinitionHash != JsonSchemaSelection.DefinitionHash(published.Value.Format,
                    published.Value.Dialect, published.Value.Content, published: true))
                return preview;

            var root = SystemGraphIds.Publication(schema.ResourceUid, published.Value.Version);
            var impact = await lifecycleImpact.AnalyzeAsync(new(root), cancellationToken);
            if (!impact.Nodes.Any(node => node.Id == root && node.Identity == schema && node.State == "publication"
                && node.Evidence is { } evidence && evidence.PublicationUid == published.Value.Uid
                && evidence.Publication == published.Value.Version && evidence.ETag == published.ETag
                && evidence.Generation == generation && evidence.Hash == published.Value.DefinitionHash))
                return preview;

            var pins = impact.Paths.Where(path => path is { Nodes: [var from, var consumer], Relations: [{ Kind: "exact-dependency" } relation] }
                    && from == root && relation.Target == root && relation.Source == consumer
                    && impact.Nodes.Any(node => node.Id == consumer && node.State == "publication"))
                .Select(path => new BootstrapUnlistImpactPath(path.Nodes, "fixed-publication")).ToArray();
            preview = preview with { PreviousRevision = previous.Revision, PreviousDefinitionHash = published.Value.DefinitionHash, PinnedPublications = pins };
            if (impact.Truncated || impact.HasCycles) return preview;

            var consumerRevision = await ReadDatasetOutputSchemaConsumerAsync(request.Consumer, published.Value, root, impact, cancellationToken);
            if (consumerRevision is null) return preview;
            return preview with
            {
                ConsumerRevision = consumerRevision,
                Status = proposedHash == published.Value.DefinitionHash
                    ? BootstrapSchemaMigrationStatus.Compatible : BootstrapSchemaMigrationStatus.Incompatible
            };
        }
        catch (Exception exception) when (exception is BootstrapApprovedPreflightException or ResourceScopeAccessDeniedException or SystemGraphException)
        { return preview; }
    }

    private async Task<BootstrapCompositionDependencyRevision?> ReadDatasetOutputSchemaConsumerAsync(ResourceLifecycleTarget target,
        SchemaVersionResource publication, string root, SystemGraphImpactResult graph, CancellationToken cancellationToken)
    {
        var current = await ReadUnlistTargetAsync(target, cancellationToken);
        if (current.Governance.Origin.Kind != ResourceOriginKind.User || !current.State.IsListed) return null;
        var stored = await store.GetExactAsync<DataSourceResource>(target.Address, cancellationToken);
        if (stored is null || stored.Value.Uid != target.Uid || stored.ETag != current.Revision.ETag
            || stored.Value.Definition is not { Enabled: true, Dataset: { } dataset }
            || dataset.OutputSchemaBinding is not { Inline: null, Reference: { } binding }
            || dataset.OutputSchemaSnapshot is not { Source: { } pin, ArtifactContent: null, Derivation: null } snapshot
            || !UsesSchemaRoot(binding, publication, target.Address.ScopeRef, target.Address.Namespace)
            || !UsesSchemaRoot(pin, publication, null, null)
            || snapshot.SchemaUid != publication.SchemaUid || snapshot.SchemaGeneration != publication.SchemaGeneration
            || snapshot.Format != publication.Format || snapshot.Dialect != publication.Dialect
            || snapshot.Content.ValueKind == JsonValueKind.Undefined
            || snapshot.ParentDefinitionHash != publication.DefinitionHash || snapshot.DefinitionHash != publication.DefinitionHash
            || JsonSchemaSelection.DefinitionHash(snapshot.Format, snapshot.Dialect, snapshot.Content, published: true) != publication.DefinitionHash)
            return null;

        var consumer = SystemGraphIds.Definition(target.Uid);
        var identity = new SystemGraphIdentity(target.Uid, target.Address.ScopeRef, target.Address.Namespace, target.Address.Kind, target.Address.Name);
        return graph.Nodes.Any(node => node.Id == consumer && node.Identity == identity && node.State == "definition"
                && node.Evidence is { } evidence && evidence.ETag == current.Revision.ETag && evidence.Generation == current.Revision.Generation)
            && graph.Paths.Any(path => path is { Nodes: [var from, var to], Relations: [var relation] } && from == root && to == consumer
                && relation.Source == consumer && relation.Target == root && relation.Kind == "exact-dependency"
                && relation.SourceField == DatasetOutputSchemaField && string.IsNullOrEmpty(relation.TargetField)
                && relation.SelectedPublication == publication.Version && relation.ExpectedHash == publication.DefinitionHash
                && relation.ParentHash == publication.DefinitionHash)
            ? current.Revision : null;
    }

    private static bool UsesSchemaRoot(SchemaVersionReference reference, SchemaVersionResource publication,
        ResourceScopeRef? fallbackScope, ResourceNamespace? fallbackNamespace) =>
        (reference.ScopeRef ?? fallbackScope) == publication.ScopeRef && (reference.Namespace ?? fallbackNamespace) == publication.SchemaNamespace
        && reference.Name == publication.SchemaName && reference.Version == publication.Version && string.IsNullOrEmpty(reference.SchemaPath);
}
