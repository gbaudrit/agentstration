using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Tools;

public sealed partial class ToolDefinitionService
{
    public Task<ToolRelayPublicationEvidence> ReviewRelayPublicationAsync(ResourceScopeRef owner, ResourceNamespace ns,
        string name, string sourceVersion, string targetVersion, long previousSourceGeneration, Guid upstreamUid,
        long currentSourceGeneration, CancellationToken ct) =>
        InRelayPublicationOwnerAsync(owner, async token =>
        {
            _ = RequireRelayPublicationStore();
            var draft = await ReadRelayPublicationDraftAsync(owner, ns, name, token);
            var review = await PrepareRelayPublicationAsync(draft, sourceVersion, targetVersion, previousSourceGeneration,
                upstreamUid, currentSourceGeneration, token);
            if (await GetPublicationAsync(review.Publication.Name, ns, owner, token) is not null
                || await GetMaterializedRelayAsync(review.Publication.Name, ns, owner, token) is not null)
                throw RelayPublicationConflict();
            return review.Evidence;
        }, ct);

    public Task<ToolRelayPublicationReceipt> PublishReviewedRelayAsync(Guid actionId, ToolRelayPublicationEvidence evidence,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (actionId == Guid.Empty || evidence.Draft.Kind != ToolResourceKinds.ToolDefinition)
            throw RelayPublicationConflict();

        var owner = evidence.Draft.Scope;
        return InRelayPublicationOwnerAsync(owner, async token =>
        {
            var publicationStore = RequireRelayPublicationStore();
            var draft = await ReadRelayPublicationDraftAsync(owner, evidence.Draft.Namespace, evidence.Draft.Name, token);
            if (draft.Value.Uid != evidence.Draft.Uid) throw RelayPublicationConflict();

            var evidenceKey = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));
            var existing = await publicationStore.FindRelayPublicationAsync(owner, actionId, token);
            if (existing is not null)
            {
                if (existing.EvidenceKey != evidenceKey) throw RelayPublicationConflict();
                return existing;
            }

            if (RelayPublicationStamp(draft) != evidence.Draft) throw RelayPublicationConflict();
            var review = await PrepareRelayPublicationAsync(draft, evidence.PreviousVersion, evidence.TargetVersion,
                evidence.PreviousSourceGeneration, evidence.Upstream.Uid, evidence.Upstream.Generation, token);
            if (review.Evidence != evidence) throw RelayPublicationConflict();

            var publication = review.Publication with { Uid = Guid.NewGuid() };
            var materialized = BuildMaterializedTool(publication, publication.PublishedAt);
            return await publicationStore.CommitRelayPublicationAsync(actionId, evidenceKey, evidence, publication, materialized, token)
                ?? throw RelayPublicationConflict();
        }, ct);
    }

    private Task<T> InRelayPublicationOwnerAsync<T>(ResourceScopeRef owner, Func<CancellationToken, Task<T>> operation, CancellationToken ct) =>
        (scopeOperations ?? throw RelayPublicationUnavailable()).WriteAsync(ToolResourceKinds.ToolDefinition,
            owner, AuthorizationPermissions.ResourcesWrite, operation, ct);

    private IToolRelayPublicationStore RequireRelayPublicationStore() => store as IToolRelayPublicationStore
        ?? throw new ToolDefinitionValidationException("tool_relay_publication_unsupported", "This store cannot conditionally publish a relay.");

    private async Task<StoredResource<ToolDefinitionResource>> ReadRelayPublicationDraftAsync(ResourceScopeRef owner,
        ResourceNamespace ns, string name, CancellationToken ct)
    {
        var draft = await GetExactAsync(name, ns, owner, ct) ?? throw RelayPublicationUnavailable();
        if (draft.Value.Governance.IsManaged) throw RelayPublicationUnavailable();
        return draft;
    }

    private async Task<RelayPublicationPreparation> PrepareRelayPublicationAsync(StoredResource<ToolDefinitionResource> draft,
        string sourceVersion, string targetVersion, long previousSourceGeneration, Guid upstreamUid,
        long currentSourceGeneration, CancellationToken ct)
    {
        ValidateVersion(sourceVersion);
        ValidateVersion(targetVersion);
        var value = draft.Value;
        var owner = value.ScopeRef!.Value;
        var ns = value.Namespace;
        if (Version.Parse(targetVersion) <= Version.Parse(sourceVersion) || upstreamUid == Guid.Empty
            || previousSourceGeneration < 0 || previousSourceGeneration >= currentSourceGeneration
            || !IsOrdinaryRelay(value.Definition) || HasLinkedRelayPolicy(value) || value.SchemaBindings.Count != 0
            || value.Definition is not RelayToolDefinitionProperties authored || authored.Version != targetVersion
            || !MatchesRelayUpstream(authored.Target, owner, ns, upstreamUid, currentSourceGeneration))
            throw RelayPublicationUnavailable();

        var previous = await GetPublicationAsync(VersionName(value.Name, sourceVersion), ns, owner, ct)
            ?? throw RelayPublicationUnavailable();
        var old = previous.Value;
        if (old.DefinitionUid != value.Uid || old.DefinitionName != value.Name || old.Governance.IsManaged
            || old.RelayDepth != 1 || old.BindingIdentities.Count != 0 || !IsOrdinaryRelay(old.Definition) || HasLinkedRelayPolicy(old)
            || old.Definition is not RelayToolDefinitionProperties historical || historical.Version != sourceVersion
            || !MatchesRelayUpstream(historical.Target, owner, ns, upstreamUid, previousSourceGeneration)
            || old.Source is not { } historicalSource || !IsOrdinaryRelaySource(historicalSource, historical.Target))
            throw RelayPublicationUnavailable();

        var previousMaterialization = await GetMaterializedRelayAsync(old.Name, ns, owner, ct) ?? throw RelayPublicationUnavailable();
        var relayProvider = await ReadRelayProviderAsync(owner, ns, ct);
        if (!MatchesRelayMaterialization(previousMaterialization.Value, old, historical, relayProvider.Value))
            throw RelayPublicationUnavailable();

        // The predecessor's pinned upstream revision may have rotated out since it was published.
        var (tool, provider) = await ResolveRelaySourceDocumentsAsync(authored.Target, owner, ct);
        var source = new ToolRelaySource(tool.Value, provider.Value);
        if (!IsOrdinaryRelaySource(source, authored.Target) || source.Tool.Name != historicalSource.Tool.Name
            || source.Tool.Definition.ExternalId != historicalSource.Tool.Definition.ExternalId
            || source.Provider.Name != historicalSource.Provider.Name || source.Provider.Uid != historicalSource.Provider.Uid
            || source.Provider.Generation < historicalSource.Provider.Generation
            || source.Provider.Definition.ProviderType != historicalSource.Provider.Definition.ProviderType)
            throw RelayPublicationUnavailable();

        ToolExecutionPolicy.Validate(authored.Execution);
        var sourceSchema = source.Tool.Definition.Schema!;
        var properties = authored with
        {
            Publish = false,
            InputSchema = ToolRelayArguments.PublicSchema(sourceSchema.Input, []),
            OutputSchema = sourceSchema.Output?.Clone(),
            RequiresApproval = authored.RequiresApproval || source.Tool.Definition.RequiresApproval
        };
        ToolContinuationContract.Validate(properties.Continuation, properties.InputSchema, properties.OutputSchema);
        if (historical.Execution != properties.Execution || historical.Continuation != properties.Continuation
            || historical.RequiresApproval && !properties.RequiresApproval
            || !SameSchema(historical.InputSchema, properties.InputSchema) || !SameSchema(historical.OutputSchema, properties.OutputSchema)
            || !SameSchema(authored.InputSchema, properties.InputSchema) || !SameSchema(authored.OutputSchema, properties.OutputSchema))
            throw RelayPublicationUnavailable();

        var evidence = new ToolRelayPublicationEvidence(RelayPublicationStamp(draft), RelayPublicationStamp(previous),
            RelayPublicationStamp(previousMaterialization), RelayPublicationStamp(tool), RelayPublicationStamp(provider),
            RelayPublicationStamp(relayProvider), sourceVersion, targetVersion, previousSourceGeneration);
        var publication = new ToolDefinitionVersionResource
        {
            ApiVersion = value.ApiVersion,
            Kind = ToolResourceKinds.ToolDefinitionVersion,
            Metadata = value.Metadata with { Name = VersionName(value.Name, targetVersion) },
            ScopeRef = owner,
            DefinitionName = value.Name,
            DefinitionUid = value.Uid,
            Definition = properties,
            Source = source,
            RelayDepth = 1,
            PublishedAt = timeProvider.GetUtcNow(),
            Generation = 1,
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded }
        };
        return new(evidence, publication);
    }

    private Task<StoredResource<ToolResource>?> GetMaterializedRelayAsync(string publicationName, ResourceNamespace ns,
        ResourceScopeRef owner, CancellationToken ct) => store.GetExactAsync<ToolResource>(ScopedResourceAddress.Create(owner,
            ns, ToolResourceKinds.Tool, AgentstrationToolProvider.ToolResourceName(publicationName)), ct);

    private async Task<StoredResource<ToolProviderResource>> ReadRelayProviderAsync(ResourceScopeRef owner, ResourceNamespace ns,
        CancellationToken ct)
    {
        var provider = await store.GetExactAsync<ToolProviderResource>(ScopedResourceAddress.Create(owner, ns,
            ToolResourceKinds.ToolProvider, AgentstrationToolProvider.Name), ct);
        if (provider?.Value.Definition is not { Enabled: true, ProviderType: ToolProviderType.Mcp, Mcp.Internal: true }
            || HasLinkedRelayPolicy(provider.Value))
            throw RelayPublicationUnavailable();
        return provider;
    }

    private static bool IsOrdinaryRelay(ToolDefinitionProperties definition) => definition is RelayToolDefinitionProperties
    {
        Enabled: true, Bindings.Count: 0, InputEnvelope: null, FixedArguments: null,
        InputSchemaBinding: null, OutputSchemaBinding: null
    };

    private static bool MatchesRelayUpstream(ToolRelayTarget target, ResourceScopeRef owner, ResourceNamespace ns, Guid uid, long generation) =>
        target.ScopeRef == owner && target.Namespace == ns && target.Uid == uid && target.Generation == generation;

    private static bool IsOrdinaryRelaySource(ToolRelaySource source, ToolRelayTarget target) =>
        source.Tool.Uid == target.Uid && source.Tool.Generation == target.Generation && source.Tool.Name == target.Name
        && source.Tool.ScopeRef == target.ScopeRef && source.Tool.Namespace == target.Namespace && !HasLinkedRelayPolicy(source.Tool)
        && source.Tool.Definition is { Enabled: true, Discovery.Available: true, Schema: not null, Provider: { } reference }
        && !source.Tool.Definition.Metadata.ContainsKey("agentstration.toolDefinitionUid")
        && !source.Tool.Definition.Metadata.ContainsKey("agentstration.relayDepth")
        && reference.Name == source.Provider.Name && (reference.ScopeRef ?? target.ScopeRef) == target.ScopeRef
        && (reference.Namespace ?? target.Namespace) == target.Namespace && source.Provider.ScopeRef == target.ScopeRef
        && source.Provider.Namespace == target.Namespace && !HasLinkedRelayPolicy(source.Provider)
        && source.Provider.Name != AgentstrationToolProvider.Name && source.Provider.Definition.Enabled
        && source.Provider.Definition.Mcp?.Internal != true;

    private static bool MatchesRelayMaterialization(ToolResource tool, ToolDefinitionVersionResource publication,
        RelayToolDefinitionProperties definition, ToolProviderResource relayProvider) =>
        tool.ScopeRef == publication.ScopeRef && tool.Namespace == publication.Namespace
        && !tool.Governance.IsManaged && !HasLinkedRelayPolicy(tool)
        && tool.Definition is { Enabled: true, Discovery.Available: true, Schema: { } schema, Provider: { } provider }
        && provider.Name == relayProvider.Name && provider.ScopeRef == relayProvider.ScopeRef && provider.Namespace == relayProvider.Namespace
        && tool.Definition.ExternalId == publication.Name && tool.Definition.Version == definition.Version
        && tool.Definition.Execution == definition.Execution && tool.Definition.RequiresApproval == definition.RequiresApproval
        && HasRelayPublicationUid(tool, "agentstration.toolDefinitionUid", publication.DefinitionUid)
        && HasRelayPublicationUid(tool, "agentstration.toolPublicationUid", publication.Uid)
        && SameSchema(schema.Input, definition.InputSchema) && SameSchema(schema.Output, definition.OutputSchema);

    private static bool HasRelayPublicationUid(ToolResource tool, string key, Guid uid) => uid != Guid.Empty
        && tool.Definition.Metadata.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
        && value.TryGetGuid(out var recorded) && recorded == uid;

    private static bool HasLinkedRelayPolicy(Resource resource) => resource.Metadata.Annotations.ContainsKey(ResourceAccessPolicyLink.SourceUid)
        || resource.Metadata.Annotations.ContainsKey(ResourceAccessPolicyLink.SourceKind);

    private static ToolRelayPublicationStamp RelayPublicationStamp<T>(StoredResource<T> stored) where T : Resource =>
        new(stored.Value.ScopeRef!.Value, stored.Value.Namespace, stored.Value.Kind, stored.Value.Name, stored.Value.Uid,
            stored.Value.Generation, stored.ETag);

    private static ToolDefinitionValidationException RelayPublicationUnavailable() =>
        new("tool_relay_publication_unavailable", "The selected draft and relay publication do not support this exact source update.");

    private static ResourceConcurrencyException RelayPublicationConflict() =>
        new("The reviewed relay evidence or its publication slot changed. Review the current selection.");

    private sealed record RelayPublicationPreparation(ToolRelayPublicationEvidence Evidence, ToolDefinitionVersionResource Publication);
}
