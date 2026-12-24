using System.Runtime.CompilerServices;
using Agentstration.Agents;
using Agentstration.Asc.Abstractions;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.SystemGraph;

internal sealed class AgentInformationGraphContributor(IResourceStore resources, IResourceIdentityCatalog identities) : ISystemGraphContributor
{
    public string Family => "agent-information";
    public SystemGraphContributorCoverage Coverage => new(Family,
        ["configured-knowledge", "reviewed-tool-selections", "configured-knowledge-tool-paths", "configured-private-stores", "configured-memory-tools"],
        ["admitted-invocation-targets", "admitted-memory-tool-sources"]);

    public async IAsyncEnumerable<SystemGraphContribution> ReadAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var stored in ResourceSystemGraph.ReadAsync<AgentResource>(resources, scope, AgentResourceKinds.Agent, ct))
            if (stored.Value.Definition.Knowledge.Count > 0 || stored.Value.Definition.PrivateStores.Count > 0)
                await foreach (var contribution in ReadBindingsAsync(ResourceSystemGraph.Node(stored.Value), stored.Value.Definition.Knowledge, stored.Value.Definition.PrivateStores, ct))
                    yield return contribution;
        await foreach (var stored in ResourceSystemGraph.ReadAsync<AgentRevision>(resources, scope, AgentResourceKinds.AgentRevision, ct))
            if (stored.Value.Definition.Knowledge.Count > 0 || stored.Value.Definition.PrivateStores.Count > 0)
                await foreach (var contribution in ReadBindingsAsync(ResourceSystemGraph.Node(stored.Value), stored.Value.Definition.Knowledge, stored.Value.Definition.PrivateStores, ct))
                    yield return contribution;
    }

    private async IAsyncEnumerable<SystemGraphContribution> ReadBindingsAsync(SystemGraphNode agent, IReadOnlyList<RuntimeKnowledgeRequirement> requirements,
        IReadOnlyList<AgentPrivateStoreRequirement> privateStores, [EnumeratorCancellation] CancellationToken ct)
    {
        var builder = new SystemGraphContributionBuilder(agent, identities);
        foreach (var requirement in requirements)
        {
            if (requirement.Binding is not { Address.Kind: KnowledgeKinds.Binding } reference) continue;
            var binding = (await resources.GetExactAsync<KnowledgeBindingResource>(reference.Address, ct))?.Value;
            if (binding is null || binding.Uid != reference.Uid) continue;
            var field = $"definition.knowledge[{requirement.Key}]";
            var bindingId = SystemGraphIds.Definition(binding.Uid);
            var version = binding.Definition.Version;
            if (requirement.Version is { } pinned && (pinned.Address != version.Address || pinned.Uid != version.Uid || pinned.Digest != version.Digest)) continue;
            var published = (await resources.GetExactAsync<KnowledgeVersionResource>(version.Address, ct))?.Value;
            if (published is null || published.Address.Kind != KnowledgeKinds.Version || published.Uid != version.Uid || published.Digest != version.Digest) continue;
            builder.Link(bindingId, field, "agent-knowledge-binding", label: requirement.Key);
            var offer = binding.ToolOfferPublications.FirstOrDefault(value => value.Digest == requirement.ToolOfferDigest
                && value.BindingGeneration == binding.Generation && value.Version == version);
            var linkedThroughTool = false;
            foreach (var operation in requirement.Operations ?? [])
            {
                var selected = offer?.Operations.FirstOrDefault(value => value.UnitUid == operation.UnitUid && value.Name == operation.Name);
                if (selected is null || selected.Contract.Source.Address.Kind != ToolResourceKinds.Tool) continue;
                if (!published.Units.Any(unit => unit.Uid == selected.UnitUid && unit.Definition.Key == selected.UnitKey)
                    || !binding.Definition.Units.Any(unit => unit.UnitUid == selected.UnitUid)) continue;
                var tool = selected.Contract.Source;
                var alias = AgentKnowledgeBindings.ToolAlias(requirement.Key, selected.UnitKey, selected.Name);
                var toolId = await builder.PinAsync(tool.Uid, field + $".operations[{operation.UnitUid:D}:{operation.Name}]", ct, tool.Generation,
                    kind: "knowledge-tool-selection", address: tool.Address, viaNodeId: bindingId, label: alias,
                    selectedPublication: published.Version, bindingHash: offer!.Digest);
                if (toolId is null) continue;
                builder.Link(SystemGraphIds.Definition(version.Uid), field + ".version", SystemGraphRelationKinds.AgentKnowledgeExploitation,
                    selectedPublication: published.Version, expectedHash: version.Digest, viaNodeId: bindingId,
                    path: new(toolId, SystemGraphIds.KnowledgeUnit(published.Uid, selected.UnitUid), alias, "agent-knowledge-version"));
                linkedThroughTool = true;
            }
            if (!linkedThroughTool)
                builder.Link(SystemGraphIds.Definition(version.Uid), field + ".version", "agent-knowledge-version",
                    selectedPublication: published.Version, expectedHash: version.Digest, viaNodeId: bindingId);
        }
        foreach (var memory in privateStores)
        {
            var field = $"definition.privateStores[{memory.Key}]";
            if (memory.Target.Existing is { } existing)
                await builder.PinAsync(existing.Uid, field, ct, kind: "agent-private-store", address: existing.Address, label: memory.Key);
            else if (memory.Target.Profile is { } profile)
                await builder.PinAsync(profile.Uid, field, ct, kind: "agent-private-store-profile", address: profile.Address,
                    expectedHash: profile.Digest, label: memory.Key);
        }
        // The Agent contributor owns the root and its exact (possibly immutable) node shape.
        var contribution = builder.Build();
        yield return contribution with { Nodes = contribution.Nodes.Skip(1).ToArray() };
        foreach (var memory in privateStores)
            if (memory.Operations.Count > 0)
                await foreach (var tool in ReadMemoryToolsAsync(agent, memory, ct))
                    yield return tool;
    }

    private async IAsyncEnumerable<SystemGraphContribution> ReadMemoryToolsAsync(SystemGraphNode agent,
        AgentPrivateStoreRequirement memory, [EnumeratorCancellation] CancellationToken ct)
    {
        var reference = memory.Target.Profile;
        Guid? borrowedStoreUid = null;
        if (memory.Target.Existing is { Address.Kind: StoreResourceKinds.Store } borrowed)
        {
            var store = (await resources.GetExactAsync<StoreResource>(borrowed.Address, ct))?.Value;
            if (store is null || store.Uid != borrowed.Uid) yield break;
            reference = store.Definition.ProfileVersion;
            borrowedStoreUid = store.Uid;
        }
        if (reference is not { Address.Kind: StoreProfileKinds.Version }) yield break;
        var profile = (await resources.GetExactAsync<StoreProfileVersionResource>(reference.Address, ct))?.Value;
        if (profile is null || profile.Uid != reference.Uid || profile.Digest != reference.Digest) yield break;

        // Admission resolves the provider Tool. The saved operation already identifies the callable alias.
        var profileIdentity = ResourceSystemGraph.Node(profile).Identity;
        var target = SystemGraphIds.Definition(borrowedStoreUid ?? profile.Uid);
        var field = $"definition.privateStores[{memory.Key}].operations";
        foreach (var operation in memory.Operations.Intersect(profile.Snapshot.Implementation.Operations))
        {
            if (AscStoreLifecycle.IsOperation(operation.Operation) || operation.Profile == AscStoreLifecycle.Profile) continue;
            var alias = AgentPrivateStoreBindings.ToolAlias(memory.Key, memory.KnowledgeKey, operation.Operation);
            var tool = new SystemGraphNode($"memory-tool:{agent.Identity.ResourceUid:D}:{memory.BindingUid:D}:{alias}",
                profileIdentity, "recorded-memory-tool")
            { PartKind = "PrivateMemoryTool", DisplayName = alias };
            yield return new([tool],
            [
                new(agent.Id, tool.Id, "agent-private-memory-tool", field, "recorded-operation") { ViaNodeId = target },
                new(tool.Id, target, "private-memory-tool-target", field, "recorded-pin")
                {
                    SelectedPublication = profile.Version, ExpectedHash = profile.Digest
                }
            ])
            { BindingOwner = agent.Identity, BindingOwnerNodeId = agent.Id };
        }
    }
}
