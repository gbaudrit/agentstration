using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Security.Contracts;

namespace Agentstration.Tools;

public sealed partial class ToolSetService
{
    public Task<ToolSetRelayAdoptionEvidence> ReviewRelayAdoptionAsync(ResourceScopeRef owner, ResourceNamespace ns,
        string name, string sourceVersion, string targetVersion, string fromRelayName, string toRelayName, CancellationToken ct) =>
        scopeOperations.WriteAsync(ToolResourceKinds.ToolSet, owner, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            _ = RequireRelayAdoptionStore();
            var draft = await ReadRelayAdoptionDraftAsync(owner, ns, name, token);
            var review = await PrepareRelayAdoptionAsync(draft, sourceVersion, targetVersion, fromRelayName, toRelayName, token);
            if (await GetVersionExactAsync(owner, ns, name, targetVersion, token) is not null)
                throw RelayAdoptionConflict();
            return review.Evidence;
        }, ct);

    public Task<ToolSetRelayAdoptionReceipt> AdoptRelayAsync(Guid actionId, ToolSetRelayAdoptionEvidence evidence,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (actionId == Guid.Empty || evidence.Draft.Kind != ToolResourceKinds.ToolSet)
            throw RelayAdoptionConflict();

        var owner = evidence.Draft.Scope;
        return scopeOperations.WriteAsync(ToolResourceKinds.ToolSet, owner, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var adoptionStore = RequireRelayAdoptionStore();
            var draft = await ReadRelayAdoptionDraftAsync(owner, evidence.Draft.Namespace, evidence.Draft.Name, token);
            if (draft.Value.Uid != evidence.Draft.Uid) throw RelayAdoptionConflict();

            var evidenceKey = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));
            var existing = await adoptionStore.FindToolSetRelayAdoptionAsync(owner, actionId, token);
            if (existing is not null)
            {
                if (existing.EvidenceKey != evidenceKey) throw RelayAdoptionConflict();
                return existing;
            }

            if (RelayAdoptionStamp(draft) != evidence.Draft) throw RelayAdoptionConflict();
            var review = await PrepareRelayAdoptionAsync(draft, draft.Value.Definition.Version, evidence.TargetVersion,
                evidence.FromRelay.Name, evidence.ToRelay.Name, token);
            if (!review.Evidence.Matches(evidence)) throw RelayAdoptionConflict();

            var committed = await adoptionStore.CommitToolSetRelayAdoptionAsync(actionId, evidenceKey, evidence,
                review.Publication, token) ?? throw RelayAdoptionConflict();
            if (committed.FirstCommit) await AuditAsync(SecurityAuditActions.ToolSetVersionPublished, owner, token);
            return committed.Receipt;
        }, ct);
    }

    private IToolSetRelayAdoptionStore RequireRelayAdoptionStore() => store as IToolSetRelayAdoptionStore
        ?? throw new ToolSetValidationException("tool_set_relay_adoption_unsupported", "This store cannot conditionally publish a ToolSet.");

    private async Task<StoredResource<ToolSetResource>> ReadRelayAdoptionDraftAsync(ResourceScopeRef owner, ResourceNamespace ns,
        string name, CancellationToken ct)
    {
        var draft = await GetExactAsync(owner, ns, name, ct) ?? throw RelayAdoptionUnavailable();
        if (draft.Value.Governance.IsManaged) throw RelayAdoptionUnavailable();
        return draft;
    }

    private async Task<RelayAdoptionPreparation> PrepareRelayAdoptionAsync(StoredResource<ToolSetResource> draft,
        string sourceVersion, string targetVersion, string fromName, string toName, CancellationToken ct)
    {
        ValidateVersion(targetVersion);
        var value = draft.Value;
        var owner = RequiredScope(value);
        var ns = value.Namespace;
        if (!value.Definition.Enabled || value.Definition.Version != sourceVersion || sourceVersion == targetVersion || fromName == toName)
            throw RelayAdoptionUnavailable();

        var source = await GetVersionExactAsync(owner, ns, value.Name, sourceVersion, ct) ?? throw RelayAdoptionUnavailable();
        var members = source.Value.Members.ToArray();
        // The atomic store accepts at most 256 secondary stamps. Each member can contribute two.
        if (members.Length > 125 || source.Value.Governance.IsManaged
            || source.Value.ToolSetUid != value.Uid || source.Value.ToolSetGeneration != value.Generation
            || source.Value.DefinitionHash != DefinitionHash(value, members) || members.Length != value.Definition.Members.Count)
            throw RelayAdoptionUnavailable();

        var from = await ReadRelayPublicationAsync(owner, ns, fromName, ct);
        var to = await ReadRelayPublicationAsync(owner, ns, toName, ct);
        var definition = await ReadExactAdoptionResourceAsync<ToolDefinitionResource>(owner, ns, ToolResourceKinds.ToolDefinition,
            to.Version.Value.DefinitionName, ct);
        if (from.Version.Value.DefinitionUid != to.Version.Value.DefinitionUid
            || from.Version.Value.DefinitionName != to.Version.Value.DefinitionName || from.Version.Value.Uid == to.Version.Value.Uid
            || !Version.TryParse(from.Version.Value.Definition.Version, out var fromVersion)
            || !Version.TryParse(to.Version.Value.Definition.Version, out var toVersion) || toVersion <= fromVersion
            || definition.Value.Uid != to.Version.Value.DefinitionUid || definition.Value.Governance.IsManaged
            || definition.Value.Definition is not RelayToolDefinitionProperties { Enabled: true } current
            || current.Version != to.Version.Value.Definition.Version)
            throw RelayAdoptionUnavailable();

        var upgradedPins = await ReviewRelaySourceAsync(owner, ns, from.Version.Value, to.Version.Value, ct);
        List<ToolSetRelayAdoptionStamp> dependencies =
        [
            RelayAdoptionStamp(from.Version),
            RelayAdoptionStamp(to.Version),
            RelayAdoptionStamp(definition),
            .. upgradedPins
        ];

        var index = -1;
        for (var memberIndex = 0; memberIndex < members.Length; memberIndex++)
        {
            ct.ThrowIfCancellationRequested();
            var pin = members[memberIndex];
            var authored = value.Definition.Members[memberIndex];
            if (pin.ToolScopeRef != owner || pin.ToolNamespace != ns || pin.ProviderScopeRef != owner || pin.ProviderNamespace != ns
                || authored.Tool.Name != pin.ToolName || (authored.Tool.ScopeRef ?? owner) != owner
                || (authored.Tool.Namespace ?? ns) != ns || authored.Capability != pin.Capability || authored.Route != pin.Route)
                throw RelayAdoptionUnavailable();
            if (pin.ToolName == fromName)
            {
                if (index >= 0 || pin.ToolUid != from.Tool.Value.Uid || pin.ToolGeneration != from.Tool.Value.Generation)
                    throw RelayAdoptionUnavailable();
                index = memberIndex;
            }
            else
            {
                if (pin.ToolName == toName) throw RelayAdoptionUnavailable();
                dependencies.Add(await ReadToolSetMemberStampAsync(pin, ct));
            }
            dependencies.Add(await ReadToolSetProviderStampAsync(pin, ct));
        }
        if (index < 0) throw RelayAdoptionUnavailable();

        var replacement = value.Definition.Members[index] with { Tool = new(toName, owner, ns) };
        var onlyReplacement = value with { Definition = value.Definition with { Members = [replacement] } };
        Validate(onlyReplacement);
        var next = (await ResolveMembersAsync(onlyReplacement, owner, ct)).Single();
        var previous = members[index];
        if (next.ToolScopeRef != owner || next.ToolNamespace != ns || next.ToolUid != to.Tool.Value.Uid
            || next.ToolGeneration != to.Tool.Value.Generation || next.ProviderScopeRef != owner || next.ProviderNamespace != ns
            || next.ProviderName != previous.ProviderName || next.ProviderUid != previous.ProviderUid
            || next.ProviderGeneration != previous.ProviderGeneration || previous.RequiresApproval && !next.RequiresApproval
            || from.Tool.Value.Definition.Execution != to.Tool.Value.Definition.Execution
            || previous.ExternalToolId != from.Version.Value.Name || next.ExternalToolId != to.Version.Value.Name
            || !ToolDefinitionService.SameSchema(previous.InputSchema, next.InputSchema)
            || !ToolDefinitionService.SameSchema(previous.OutputSchema, next.OutputSchema))
            throw RelayAdoptionUnavailable();
        dependencies.Add(await ReadToolSetProviderStampAsync(next, ct));
        members[index] = next;

        var evidence = new ToolSetRelayAdoptionEvidence(RelayAdoptionStamp(draft), RelayAdoptionStamp(source),
            RelayAdoptionStamp(from.Tool), RelayAdoptionStamp(to.Tool), targetVersion,
            dependencies.Distinct().OrderBy(stamp => stamp.Kind, StringComparer.Ordinal)
                .ThenBy(stamp => stamp.Name, StringComparer.Ordinal).ToArray());
        var publication = new ToolSetVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolSetVersion,
            Metadata = source.Value.Metadata with { Name = VersionResourceName(value.Name, targetVersion) },
            ScopeRef = owner,
            ToolSetUid = value.Uid,
            ToolSetName = value.Name,
            ToolSetGeneration = value.Generation,
            Version = targetVersion,
            DefinitionHash = DefinitionHash(value with { Definition = value.Definition with { Version = targetVersion } }, members),
            PublishedAt = timeProvider.GetUtcNow(),
            Members = members,
            Generation = 1,
            Status = Succeeded()
        };
        return new(evidence, publication);
    }

    private async Task<RelayPublication> ReadRelayPublicationAsync(ResourceScopeRef owner, ResourceNamespace ns,
        string name, CancellationToken ct)
    {
        var tool = await ReadExactAdoptionResourceAsync<ToolResource>(owner, ns, ToolResourceKinds.Tool, name, ct);
        var properties = tool.Value.Definition;
        if (!properties.Enabled || properties.Discovery?.Available != true || properties.Schema is null
            || properties.Provider is not { Name: AgentstrationToolProvider.Name, ScopeRef: { } providerScope, Namespace: { } providerNamespace }
            || providerScope != owner || providerNamespace != ns || properties.ExternalId is not { } publicationName
            || !TryReadRelayIdentity(properties, "agentstration.toolDefinitionUid", out var definitionUid)
            || !TryReadRelayIdentity(properties, "agentstration.toolPublicationUid", out var publicationUid)
            || AgentstrationToolProvider.ToolResourceName(publicationName) != name)
            throw RelayAdoptionUnavailable();

        var publication = await ReadExactAdoptionResourceAsync<ToolDefinitionVersionResource>(owner, ns,
            ToolResourceKinds.ToolDefinitionVersion, publicationName, ct);
        var version = publication.Value;
        if (version.Uid != publicationUid || version.DefinitionUid != definitionUid
            || version.Definition is not RelayToolDefinitionProperties { Enabled: true, Bindings.Count: 0, InputEnvelope: null } relay
            || version.BindingIdentities.Count != 0 || version.RelayDepth != 1 || relay.Version != properties.Version
            || ToolDefinitionService.VersionName(version.DefinitionName, relay.Version) != publicationName
            || relay.RequiresApproval != properties.RequiresApproval || relay.Execution != properties.Execution
            || !ToolDefinitionService.SameSchema(relay.InputSchema, properties.Schema.Input)
            || !ToolDefinitionService.SameSchema(relay.OutputSchema, properties.Schema.Output))
            throw RelayAdoptionUnavailable();
        return new(tool, publication);
    }

    private async Task<IReadOnlyList<ToolSetRelayAdoptionStamp>> ReviewRelaySourceAsync(ResourceScopeRef owner, ResourceNamespace ns,
        ToolDefinitionVersionResource previous, ToolDefinitionVersionResource next, CancellationToken ct)
    {
        var before = RequireRelaySource(previous, owner, ns);
        var after = RequireRelaySource(next, owner, ns);
        if (before.Tool.Uid != after.Tool.Uid || before.Tool.Name != after.Tool.Name || before.Tool.Generation > after.Tool.Generation
            || before.Provider.Uid != after.Provider.Uid || before.Provider.Name != after.Provider.Name
            || before.Provider.Generation > after.Provider.Generation)
            throw RelayAdoptionUnavailable();

        // The predecessor's recorded source can be stale by design. Only the successor must still resolve.
        var tool = await ReadExactAdoptionResourceAsync<ToolResource>(owner, ns, ToolResourceKinds.Tool, after.Tool.Name, ct);
        var provider = await ReadExactAdoptionResourceAsync<ToolProviderResource>(owner, ns, ToolResourceKinds.ToolProvider,
            after.Provider.Name, ct);
        if (tool.Value.Uid != after.Tool.Uid || tool.Value.Generation != after.Tool.Generation
            || !tool.Value.Definition.Enabled || tool.Value.Definition.Discovery?.Available != true
            || provider.Value.Uid != after.Provider.Uid || provider.Value.Generation != after.Provider.Generation
            || !provider.Value.Definition.Enabled)
            throw RelayAdoptionUnavailable();
        return [RelayAdoptionStamp(tool), RelayAdoptionStamp(provider)];
    }

    private static ToolRelaySource RequireRelaySource(ToolDefinitionVersionResource publication, ResourceScopeRef owner, ResourceNamespace ns)
    {
        if (publication.Definition is not RelayToolDefinitionProperties relay || publication.Source is not { } source
            || relay.Target is not { } target || target.ScopeRef != owner || target.Namespace != ns
            || source.Tool.ScopeRef != owner || source.Tool.Namespace != ns || source.Tool.Name != target.Name
            || source.Tool.Uid != target.Uid || source.Tool.Generation != target.Generation
            || source.Provider.ScopeRef != owner || source.Provider.Namespace != ns
            || source.Tool.Definition.Provider is not { } reference || (reference.ScopeRef ?? owner) != owner
            || (reference.Namespace ?? ns) != ns || reference.Name != source.Provider.Name)
            throw RelayAdoptionUnavailable();
        return source;
    }

    private async Task<ToolSetRelayAdoptionStamp> ReadToolSetMemberStampAsync(PublishedToolSetMember member, CancellationToken ct)
    {
        var tool = await ReadExactAdoptionResourceAsync<ToolResource>(member.ToolScopeRef, member.ToolNamespace,
            ToolResourceKinds.Tool, member.ToolName, ct);
        if (tool.Value.Uid != member.ToolUid || tool.Value.Generation != member.ToolGeneration
            || !tool.Value.Definition.Enabled || tool.Value.Definition.Discovery?.Available != true)
            throw RelayAdoptionUnavailable();
        return RelayAdoptionStamp(tool);
    }

    private async Task<ToolSetRelayAdoptionStamp> ReadToolSetProviderStampAsync(PublishedToolSetMember member, CancellationToken ct)
    {
        var provider = await ReadExactAdoptionResourceAsync<ToolProviderResource>(member.ProviderScopeRef, member.ProviderNamespace,
            ToolResourceKinds.ToolProvider, member.ProviderName, ct);
        if (provider.Value.Uid != member.ProviderUid || provider.Value.Generation != member.ProviderGeneration
            || !provider.Value.Definition.Enabled || member.ProviderName == AgentstrationToolProvider.Name
                && provider.Value.Definition is not { ProviderType: ToolProviderType.Mcp, Mcp.Internal: true })
            throw RelayAdoptionUnavailable();
        return RelayAdoptionStamp(provider);
    }

    private async Task<StoredResource<T>> ReadExactAdoptionResourceAsync<T>(ResourceScopeRef owner, ResourceNamespace ns,
        string kind, string name, CancellationToken ct) where T : Resource =>
        await store.GetExactAsync<T>(ScopedResourceAddress.Create(owner, ns, kind, name), ct) ?? throw RelayAdoptionUnavailable();

    private static bool TryReadRelayIdentity(ToolResourceProperties properties, string key, out Guid uid)
    {
        uid = Guid.Empty;
        return properties.Metadata.TryGetValue(key, out var value) && value.ValueKind == JsonValueKind.String
            && value.TryGetGuid(out uid) && uid != Guid.Empty;
    }

    private static ToolSetRelayAdoptionStamp RelayAdoptionStamp<T>(StoredResource<T> stored) where T : Resource =>
        new(RequiredScope(stored.Value), stored.Value.Namespace, stored.Value.Kind, stored.Value.Name, stored.Value.Uid,
            stored.Value.Generation, stored.ETag);

    private static ToolSetValidationException RelayAdoptionUnavailable() =>
        new("tool_set_relay_adoption_unavailable", "The selected ToolSet and relay publications do not support this adoption.");

    private static ResourceConcurrencyException RelayAdoptionConflict() =>
        new("The ToolSet adoption evidence or requested publication changed. Review the current selection.");

    private sealed record RelayPublication(StoredResource<ToolResource> Tool, StoredResource<ToolDefinitionVersionResource> Version);
    private sealed record RelayAdoptionPreparation(ToolSetRelayAdoptionEvidence Evidence, ToolSetVersionResource Publication);
}
