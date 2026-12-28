using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Agents;

public sealed partial class AgentManagementService
{
    public Task<AgentToolSetAdoptionEvidence> ReviewToolSetAdoptionAsync(ResourceScopeRef owner, ResourceNamespace ns,
        string agentName, string sourceRevisionName, string toolSetName, string previousVersion, string targetVersion,
        CancellationToken ct) => InAgentOwnerAsync(owner, async token =>
    {
        _ = RequireToolSetAdoptionStore();
        var agent = await ReadToolSetAdoptionResourceAsync<AgentResource>(owner, ns, AgentResourceKinds.Agent, agentName, token);
        var prepared = await PrepareToolSetAdoptionAsync(agent, sourceRevisionName, toolSetName, previousVersion, targetVersion, token);
        return prepared.Evidence;
    }, ct);

    public Task<AgentToolSetAdoptionReceipt?> FindToolSetAdoptionResultAsync(Guid actionId, AgentToolSetAdoptionEvidence evidence,
        CancellationToken ct) => InAgentOwnerAsync<AgentToolSetAdoptionReceipt?>(evidence.Agent.Scope, async token =>
    {
        var receipt = await RequireToolSetAdoptionStore().FindToolSetAdoptionAsync(evidence.Agent.Scope, actionId, token);
        return receipt is null ? null : await AuthorizeToolSetAdoptionReceiptAsync(receipt, evidence, ToolSetAdoptionEvidenceKey(evidence), token);
    }, ct);

    public Task<AgentToolSetAdoptionReceipt> AdoptToolSetAsync(Guid actionId, AgentToolSetAdoptionEvidence evidence,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (actionId == Guid.Empty || evidence.Agent.Kind != AgentResourceKinds.Agent)
            throw ToolSetAdoptionConflict();

        var owner = evidence.Agent.Scope;
        return InAgentOwnerAsync(owner, async token =>
        {
            var adoptionStore = RequireToolSetAdoptionStore();
            var evidenceKey = ToolSetAdoptionEvidenceKey(evidence);
            if (await adoptionStore.FindToolSetAdoptionAsync(owner, actionId, token) is { } existing)
                return await AuthorizeToolSetAdoptionReceiptAsync(existing, evidence, evidenceKey, token);

            var agent = await ReadToolSetAdoptionResourceAsync<AgentResource>(owner, evidence.Agent.Namespace,
                AgentResourceKinds.Agent, evidence.Agent.Name, token);
            if (agent.Value.Governance.IsManaged || AdoptionStamp(agent) != evidence.Agent) throw ToolSetAdoptionConflict();

            ToolSetAdoptionPreparation review;
            try
            {
                review = await PrepareToolSetAdoptionAsync(agent, evidence.SourceRevision.Name, evidence.ToolSet.Name,
                    evidence.PreviousVersion, evidence.TargetVersion, token);
                if (!review.Evidence.Matches(evidence)) throw ToolSetAdoptionConflict();
            }
            catch (Exception exception) when (exception is AgentDefinitionValidationException or ResourceConcurrencyException)
            {
                // An identical confirmation can publish R2 while this request is still verifying the original review.
                if (await adoptionStore.FindToolSetAdoptionAsync(owner, actionId, token) is not { } concurrent) throw;
                return await AuthorizeToolSetAdoptionReceiptAsync(concurrent, evidence, evidenceKey, token);
            }

            var committed = await adoptionStore.CommitToolSetAdoptionAsync(actionId, evidenceKey, evidence, review.Revision, token)
                ?? throw ToolSetAdoptionConflict();
            return committed.FirstCommit ? committed.Receipt
                : await AuthorizeToolSetAdoptionReceiptAsync(committed.Receipt, evidence, evidenceKey, token);
        }, ct);
    }

    private static string ToolSetAdoptionEvidenceKey(AgentToolSetAdoptionEvidence evidence) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(evidence)));

    private IAgentToolSetAdoptionStore RequireToolSetAdoptionStore() => store as IAgentToolSetAdoptionStore
        ?? throw new AgentDefinitionValidationException("agent_tool_set_adoption_unsupported", "This store cannot conditionally publish an Agent revision.");

    private async Task<AgentToolSetAdoptionReceipt> AuthorizeToolSetAdoptionReceiptAsync(AgentToolSetAdoptionReceipt receipt,
        AgentToolSetAdoptionEvidence evidence, string evidenceKey, CancellationToken ct)
    {
        if (receipt.EvidenceKey != evidenceKey) throw ToolSetAdoptionConflict();
        var agent = await store.GetExactAsync<AgentResource>(evidence.Agent.Address, ct);
        if (agent is null || agent.Value.Uid != evidence.Agent.Uid || agent.Value.Governance.IsManaged)
            throw new AgentToolSetAdoptionReceiptAccessException();
        foreach (var dependency in evidence.Dependencies.Where(dependency => dependency.Resource.Scope != evidence.Agent.Scope))
        {
            // A receipt records immutable history. Revalidate Use on the current identity without requiring its historical generation.
            var resource = dependency.Resource;
            var identity = new ResourceAccessIdentity(resource.Uid, resource.Scope, resource.Namespace, resource.Kind);
            if (!(await accessPolicies.EvaluateReadOnlyAsync(identity, evidence.Agent.Scope, ResourceAccessAction.Use, ct)).Allowed)
                throw new AgentToolSetAdoptionReceiptAccessException();
        }
        return receipt;
    }

    private async Task<ToolSetAdoptionPreparation> PrepareToolSetAdoptionAsync(StoredResource<AgentResource> agent,
        string sourceRevisionName, string toolSetName, string previousVersion, string targetVersion, CancellationToken ct)
    {
        var value = agent.Value;
        var owner = value.ScopeRef!.Value;
        var ns = value.Namespace;
        if (value.Governance.IsManaged || value.Generation <= 1 || previousVersion == targetVersion
            || string.IsNullOrWhiteSpace(previousVersion) || string.IsNullOrWhiteSpace(targetVersion)
            || value.Definition is not
            {
                Tools.Count: <= 32, ToolSets: [var selection], Knowledge.Count: 0, PrivateStores.Count: 0,
                InputSchemaBinding: null, OutputSchemaBinding: null
            }
            || selection.Members.Count != 0 || selection.Version != targetVersion || selection.ToolSet.Name != toolSetName)
            throw ToolSetAdoptionUnavailable();

        var projected = value with
        {
            Generation = value.Generation - 1,
            Definition = value.Definition with { ToolSets = [selection with { Version = previousVersion }] }
        };
        var source = await ReadAdoptionSourceAsync(projected, owner, ct);
        if (source is null || source.Value.Name != sourceRevisionName || source.Value.Governance.IsManaged
            || source.Value.Definition is not
            {
                Knowledge.Count: 0, PrivateStores.Count: 0, SchemaBindings.Count: 0,
                ToolSetAssignments.Count: 1, ModelProfilePin: { } modelPin, RuntimeProfilePin: { } runtimePin
            }
            || source.Value.Definition.AgentId != value.Uid || source.Value.AgentVersion != source.Value.Definition.AgentVersion
            || string.IsNullOrWhiteSpace(source.Value.DefinitionHash) || source.Value.DefinitionHash != source.Value.Definition.DefinitionHash
            || FindAdoptionPublicationSpec(projected, source.Value) is not { } spec)
            throw ToolSetAdoptionUnavailable();

        var revisionName = AgentRevision.NameFor(value.Name, value.Generation);
        var slot = ScopedResourceAddress.Create(owner, ns, AgentResourceKinds.AgentRevision, revisionName);
        if (await FindRevisionInternalAsync(value.Uid, value.Generation, ct) is not null
            || await GetRevisionInternalAsync(slot, ct) is not null)
            throw ToolSetAdoptionConflict();

        var toolSet = await references.ResolveAsync<ToolSetResource>(selection.ToolSet, ns, ToolResourceKinds.ToolSet, owner, ct);
        if (toolSet is null || toolSet.Value.ScopeRef != owner || toolSet.Value.Namespace != ns
            || toolSet.Value.Governance.IsManaged || !toolSet.Value.Definition.Enabled)
            throw ToolSetAdoptionUnavailable();
        var previous = await toolSets.GetVersionExactAsync(owner, ns, toolSetName, previousVersion, ct);
        var target = await toolSets.GetVersionExactAsync(owner, ns, toolSetName, targetVersion, ct);
        if (previous is null || target is null || previous.Value.Uid == target.Value.Uid
            || !MatchesToolSetAdoptionPublication(previous.Value, toolSet.Value)
            || !MatchesToolSetAdoptionPublication(target.Value, toolSet.Value)
            || !MatchesToolSetAdoptionAssignment(source.Value.Definition.ToolSetAssignments.Single(), previous.Value))
            throw ToolSetAdoptionUnavailable();

        var (directPins, dependencies) = await ReadToolSetAdoptionDirectPinsAsync(value.Definition.Tools, owner, ns, ct);
        var directNames = directPins.Select(pin => (pin.Namespace, pin.Name)).ToHashSet();
        if (directNames.Count != directPins.Count || previous.Value.Members.Concat(target.Value.Members)
                .Any(member => directNames.Contains((member.ToolNamespace, member.ToolName)))
            || !source.Value.Definition.ToolPins.SequenceEqual(directPins.Concat(previous.Value.Members.Select(ToolSetAdoptionMemberPin))))
            throw ToolSetAdoptionUnavailable();

        // The authorized resolution above selected the local ToolSet explicitly. Use the normal compiler inputs from that same scope.
        var scoped = value with { Definition = value.Definition with { ToolSets = [selection with { ToolSet = new(toolSetName, owner, ns) }] } };
        var (tools, assignments, pins) = await ResolveToolSetAssignmentsAsync(scoped, ct);
        if (!MatchesToolSetAdoptionAssignment(assignments.Single(), target.Value)
            || !pins.SequenceEqual(target.Value.Members.Select(ToolSetAdoptionMemberPin)))
            throw ToolSetAdoptionConflict();

        dependencies.AddRange(await ReadToolSetAdoptionMembersAsync(previous.Value, target.Value, owner, ns, ct));
        dependencies.Add(await ReadToolSetAdoptionProfileAsync<ModelProfileResource>(value.Definition.ModelProfile, modelPin,
            ns, owner, ModelResourceKinds.ModelProfile, ct));
        dependencies.Add(await ReadToolSetAdoptionProfileAsync<RuntimeProfileResource>(value.Definition.RuntimeProfile, runtimePin,
            ns, owner, RuntimeProfileResourceKinds.RuntimeProfile, ct));
        var readSet = dependencies.Distinct().OrderBy(item => item.Resource.Scope.Value, StringComparer.Ordinal)
            .ThenBy(item => item.Resource.Namespace.Value, StringComparer.Ordinal).ThenBy(item => item.Resource.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Resource.Name, StringComparer.Ordinal).ToArray();
        if (readSet.Length > 256 || readSet.Select(item => item.Resource.Uid).Distinct().Count() != readSet.Length)
            throw ToolSetAdoptionConflict();

        var compiled = compiler.Compile(value, spec, tools, assignments, [.. directPins, .. pins], modelPin, runtimePin);
        var evidence = new AgentToolSetAdoptionEvidence(AdoptionStamp(agent), AdoptionStamp(source), source.Value.DefinitionHash,
            AdoptionStamp(toolSet), AdoptionStamp(previous), AdoptionStamp(target), previousVersion, targetVersion,
            previous.Value.DefinitionHash, target.Value.DefinitionHash, readSet);
        var revision = new AgentRevision
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentRevision,
            Metadata = value.Metadata with { Name = revisionName },
            ScopeRef = owner,
            AgentUid = value.Uid,
            AgentNamespace = ns,
            AgentName = value.Name,
            AgentVersion = value.Generation,
            Definition = compiled,
            DefinitionHash = compiled.DefinitionHash,
            CreatedAt = timeProvider.GetUtcNow(),
            ProvisioningState = ProvisioningState.Succeeded,
            ToolSetAdoptionSource = source.Value.Uid
        };
        return new(evidence, revision);
    }

    private static bool MatchesToolSetAdoptionPublication(ToolSetVersionResource publication, ToolSetResource toolSet) =>
        !publication.Governance.IsManaged && publication.ScopeRef == toolSet.ScopeRef && publication.Namespace == toolSet.Namespace
        && publication.ToolSetUid == toolSet.Uid && publication.ToolSetName == toolSet.Name
        && !string.IsNullOrWhiteSpace(publication.DefinitionHash);

    private static bool MatchesToolSetAdoptionAssignment(ResolvedAgentToolSetAssignment assignment, ToolSetVersionResource publication) =>
        assignment.ToolSetUid == publication.Uid && assignment.ToolSetScopeRef == publication.ScopeRef
        && assignment.ToolSetNamespace == publication.Namespace && assignment.ToolSetName == publication.ToolSetName
        && assignment.ToolSetGeneration == publication.Generation && assignment.Version == publication.Version
        && assignment.DefinitionHash == publication.DefinitionHash && assignment.Members.SequenceEqual(publication.Members
            .Select(member => ToolResourceIdentity.CatalogId(member.ToolNamespace, member.ToolName)).Order(StringComparer.Ordinal));

    private static ResolvedResourceDependency ToolSetAdoptionMemberPin(PublishedToolSetMember member) =>
        new(member.ToolUid, member.ToolScopeRef, member.ToolNamespace, ToolResourceKinds.Tool, member.ToolName, member.ToolGeneration);

    private async Task<(IReadOnlyList<ResolvedResourceDependency> Pins, List<AgentToolSetAdoptionDependency> Dependencies)>
        ReadToolSetAdoptionDirectPinsAsync(IReadOnlyList<ResourceReference> referencesToTools, ResourceScopeRef owner,
            ResourceNamespace ns, CancellationToken ct)
    {
        List<ResolvedResourceDependency> pins = [];
        List<AgentToolSetAdoptionDependency> dependencies = [];
        foreach (var reference in referencesToTools)
        {
            var tool = await references.ResolveAsync<ToolResource>(reference, ns, ToolResourceKinds.Tool, owner, ct);
            if (tool is null || tool.Value.ScopeRef != owner || tool.Value.Namespace != ns)
                throw ToolSetAdoptionUnavailable();
            var stamp = AdoptionStamp(tool);
            pins.Add(new(stamp.Uid, stamp.Scope, stamp.Namespace, stamp.Kind, stamp.Name, stamp.Generation));
            dependencies.Add(new(stamp));
        }
        return (pins, dependencies);
    }

    private async Task<AgentToolSetAdoptionDependency> ReadToolSetAdoptionProfileAsync<T>(ResourceReference reference,
        ResolvedResourceDependency pin, ResourceNamespace ns, ResourceScopeRef owner, string kind, CancellationToken ct) where T : Resource
    {
        using var tenantResolutionScope = requestContext.AccessMode == ControlPlaneAccessMode.TenantAdministration
            ? requestScopes.PushTenant(requestContext.Current.PrincipalId, requestContext.Current.TenantId)
            : null;
        var current = await references.ResolveAsync<T>(reference, ns, kind, owner, ct);
        if (current is null || pin.Kind != kind || pin.Version is not null || current.Value.Name != pin.Name
            || current.Value.Namespace != pin.Namespace || current.Value.ScopeRef != pin.ScopeRef
            || current.Value.Uid != pin.Uid || current.Value.Generation != pin.Generation)
            throw ToolSetAdoptionUnavailable();
        var stamp = AdoptionStamp(current);
        if (stamp.Scope == owner) return new(stamp);

        var policy = await accessPolicies.GetAsync(pin.Uid, ct);
        if (policy is null || !await CanUseAdoptionDependencyAsync(stamp, owner, ct))
            throw ToolSetAdoptionUnavailable();
        if ((await accessPolicies.GetAsync(pin.Uid, ct))?.ETag != policy.ETag) throw ToolSetAdoptionConflict();
        return new(stamp, policy.ETag);
    }

    private async Task<List<AgentToolSetAdoptionDependency>> ReadToolSetAdoptionMembersAsync(ToolSetVersionResource previous,
        ToolSetVersionResource target, ResourceScopeRef owner, ResourceNamespace ns, CancellationToken ct)
    {
        if (previous.Members.Count is < 1 or > 124 || previous.Members.Count != target.Members.Count)
            throw ToolSetAdoptionUnavailable();
        List<AgentToolSetAdoptionDependency> dependencies = [];
        var replacementFound = false;
        foreach (var (before, after) in previous.Members.Zip(target.Members))
        {
            ct.ThrowIfCancellationRequested();
            var oldTool = await ReadToolSetAdoptionMemberAsync(before, owner, ns, dependencies, ct);
            if ((before with { InputSchema = after.InputSchema, OutputSchema = after.OutputSchema }) == after && SameMemberSchemas(before, after))
                continue;
            if (replacementFound || !CompatibleRelayReplacement(before, after)) throw ToolSetAdoptionUnavailable();
            var newTool = await ReadToolSetAdoptionMemberAsync(after, owner, ns, dependencies, ct);
            await ReadToolSetAdoptionRelayLineageAsync(oldTool.Value, newTool.Value, owner, ns, dependencies, ct);
            replacementFound = true;
        }
        if (!replacementFound) throw ToolSetAdoptionUnavailable();
        return dependencies;
    }

    private static bool SameMemberSchemas(PublishedToolSetMember before, PublishedToolSetMember after) =>
        ToolDefinitionService.SameSchema(before.InputSchema, after.InputSchema)
        && ToolDefinitionService.SameSchema(before.OutputSchema, after.OutputSchema);

    private static bool CompatibleRelayReplacement(PublishedToolSetMember before, PublishedToolSetMember after) =>
        before.Capability == after.Capability && before.Route == after.Route
        && before.ToolUid != after.ToolUid && before.ToolName != after.ToolName
        && before.ProviderName == AgentstrationToolProvider.Name && before.ProviderName == after.ProviderName
        && before.ProviderUid == after.ProviderUid && before.ProviderGeneration == after.ProviderGeneration
        && (!before.RequiresApproval || after.RequiresApproval) && SameMemberSchemas(before, after);

    private async Task<StoredResource<ToolResource>> ReadToolSetAdoptionMemberAsync(PublishedToolSetMember member, ResourceScopeRef owner,
        ResourceNamespace ns, List<AgentToolSetAdoptionDependency> dependencies, CancellationToken ct)
    {
        if (member.ToolScopeRef != owner || member.ToolNamespace != ns || member.ProviderScopeRef != owner || member.ProviderNamespace != ns)
            throw ToolSetAdoptionUnavailable();
        var tool = await ReadToolSetAdoptionResourceAsync<ToolResource>(owner, ns, ToolResourceKinds.Tool, member.ToolName, ct);
        var provider = await ReadToolSetAdoptionResourceAsync<ToolProviderResource>(owner, ns, ToolResourceKinds.ToolProvider, member.ProviderName, ct);
        if (tool.Value.Uid != member.ToolUid || tool.Value.Generation != member.ToolGeneration
            || tool.Value.Definition is not { Enabled: true, Discovery.Available: true, Schema: { } schema, Provider: { } reference }
            || reference.Name != member.ProviderName || (reference.ScopeRef ?? owner) != owner || (reference.Namespace ?? ns) != ns
            || tool.Value.Definition.ExternalId != member.ExternalToolId || tool.Value.Definition.RequiresApproval != member.RequiresApproval
            || !ToolDefinitionService.SameSchema(schema.Input, member.InputSchema) || !ToolDefinitionService.SameSchema(schema.Output, member.OutputSchema)
            || provider.Value.Uid != member.ProviderUid || provider.Value.Generation != member.ProviderGeneration || !provider.Value.Definition.Enabled
            || member.ProviderName == AgentstrationToolProvider.Name
                && provider.Value.Definition is not { ProviderType: ToolProviderType.Mcp, Mcp.Internal: true })
            throw ToolSetAdoptionUnavailable();
        dependencies.Add(new(AdoptionStamp(tool)));
        dependencies.Add(new(AdoptionStamp(provider)));
        return tool;
    }

    private async Task ReadToolSetAdoptionRelayLineageAsync(ToolResource before, ToolResource after, ResourceScopeRef owner,
        ResourceNamespace ns, List<AgentToolSetAdoptionDependency> dependencies, CancellationToken ct)
    {
        var old = await ReadToolSetAdoptionRelayAsync(before, owner, ns, ct);
        var next = await ReadToolSetAdoptionRelayAsync(after, owner, ns, ct);
        var beforeSource = old.Value.Source!;
        var afterSource = next.Value.Source!;
        if (old.Value.DefinitionUid != next.Value.DefinitionUid || old.Value.DefinitionName != next.Value.DefinitionName
            || !Version.TryParse(old.Value.Definition.Version, out var previousVersion)
            || !Version.TryParse(next.Value.Definition.Version, out var targetVersion) || targetVersion <= previousVersion
            || old.Value.Definition.Execution != next.Value.Definition.Execution
            || beforeSource.Tool.Uid != afterSource.Tool.Uid || beforeSource.Tool.Name != afterSource.Tool.Name
            || beforeSource.Tool.Generation > afterSource.Tool.Generation || beforeSource.Tool.Definition.ExternalId != afterSource.Tool.Definition.ExternalId
            || beforeSource.Provider.Uid != afterSource.Provider.Uid || beforeSource.Provider.Name != afterSource.Provider.Name
            || beforeSource.Provider.Generation > afterSource.Provider.Generation
            || beforeSource.Provider.Definition.ProviderType != afterSource.Provider.Definition.ProviderType)
            throw ToolSetAdoptionUnavailable();

        var draft = await ReadToolSetAdoptionResourceAsync<ToolDefinitionResource>(owner, ns, ToolResourceKinds.ToolDefinition, next.Value.DefinitionName, ct);
        var upstream = await ReadToolSetAdoptionResourceAsync<ToolResource>(owner, ns, ToolResourceKinds.Tool, afterSource.Tool.Name, ct);
        var provider = await ReadToolSetAdoptionResourceAsync<ToolProviderResource>(owner, ns, ToolResourceKinds.ToolProvider, afterSource.Provider.Name, ct);
        if (draft.Value.Uid != next.Value.DefinitionUid || draft.Value.Governance.IsManaged
            || draft.Value.Definition is not RelayToolDefinitionProperties { Enabled: true } prepared
            || prepared.Version != next.Value.Definition.Version
            || prepared.Target != ((RelayToolDefinitionProperties)next.Value.Definition).Target
            || upstream.Value.Uid != afterSource.Tool.Uid || upstream.Value.Generation != afterSource.Tool.Generation
            || upstream.Value.Definition is not { Enabled: true, Discovery.Available: true, Schema: not null }
            || provider.Value.Uid != afterSource.Provider.Uid || provider.Value.Generation != afterSource.Provider.Generation
            || provider.Value.Definition is not { Enabled: true } || provider.Value.Definition.Mcp?.Internal == true)
            throw ToolSetAdoptionUnavailable();
        dependencies.AddRange([new(AdoptionStamp(old)), new(AdoptionStamp(next)), new(AdoptionStamp(draft)),
            new(AdoptionStamp(upstream)), new(AdoptionStamp(provider))]);
    }

    private async Task<StoredResource<ToolDefinitionVersionResource>> ReadToolSetAdoptionRelayAsync(ToolResource tool,
        ResourceScopeRef owner, ResourceNamespace ns, CancellationToken ct)
    {
        var properties = tool.Definition;
        if (tool.Governance.IsManaged || properties.ExternalId is not { } externalId || properties.Schema is not { } schema
            || AgentstrationToolProvider.ToolResourceName(externalId) != tool.Name
            || !TryReadToolSetAdoptionRelayUid(properties, "agentstration.toolPublicationUid", out var publicationUid)
            || !TryReadToolSetAdoptionRelayUid(properties, "agentstration.toolDefinitionUid", out var definitionUid))
            throw ToolSetAdoptionUnavailable();
        var publication = await ReadToolSetAdoptionResourceAsync<ToolDefinitionVersionResource>(owner, ns,
            ToolResourceKinds.ToolDefinitionVersion, externalId, ct);
        var value = publication.Value;
        if (value.Governance.IsManaged || value.Uid != publicationUid || value.DefinitionUid != definitionUid
            || value.RelayDepth != 1 || value.BindingIdentities.Count != 0 || value.Source is not { } source
            || value.Definition is not RelayToolDefinitionProperties
            {
                Enabled: true, Bindings.Count: 0, InputEnvelope: null,
                FixedArguments: null, InputSchemaBinding: null, OutputSchemaBinding: null
            } relay
            || relay.Version != properties.Version || ToolDefinitionService.VersionName(value.DefinitionName, relay.Version) != externalId
            || relay.Execution != properties.Execution || relay.RequiresApproval != properties.RequiresApproval
            || !ToolDefinitionService.SameSchema(relay.InputSchema, schema.Input) || !ToolDefinitionService.SameSchema(relay.OutputSchema, schema.Output)
            || relay.Target.ScopeRef != owner || relay.Target.Namespace != ns || source.Tool.ScopeRef != owner || source.Tool.Namespace != ns
            || source.Tool.Uid != relay.Target.Uid || source.Tool.Name != relay.Target.Name || source.Tool.Generation != relay.Target.Generation
            || source.Provider.ScopeRef != owner || source.Provider.Namespace != ns || source.Provider.Name == AgentstrationToolProvider.Name
            || source.Provider.Definition.Mcp?.Internal == true || source.Tool.Definition.Provider is not { } reference
            || reference.Name != source.Provider.Name || (reference.ScopeRef ?? owner) != owner || (reference.Namespace ?? ns) != ns)
            throw ToolSetAdoptionUnavailable();
        return publication;
    }

    private static bool TryReadToolSetAdoptionRelayUid(ToolResourceProperties properties, string key, out Guid uid)
    {
        uid = Guid.Empty;
        return properties.Metadata.TryGetValue(key, out var element) && element.ValueKind == JsonValueKind.String
            && element.TryGetGuid(out uid) && uid != Guid.Empty;
    }

    private async Task<StoredResource<T>> ReadToolSetAdoptionResourceAsync<T>(ResourceScopeRef owner, ResourceNamespace ns,
        string kind, string name, CancellationToken ct) where T : Resource =>
        await store.GetExactAsync<T>(ScopedResourceAddress.Create(owner, ns, kind, name), ct) ?? throw ToolSetAdoptionUnavailable();

    private static AgentDefinitionValidationException ToolSetAdoptionUnavailable() =>
        new("agent_tool_set_adoption_unavailable", "The prepared Agent, ToolSet and relay publications do not support this exact adoption.");

    private static ResourceConcurrencyException ToolSetAdoptionConflict() =>
        new("The reviewed Agent or ToolSet evidence or its publication slot changed. Review the current selection.");

    private sealed record ToolSetAdoptionPreparation(AgentToolSetAdoptionEvidence Evidence, AgentRevision Revision);
}
