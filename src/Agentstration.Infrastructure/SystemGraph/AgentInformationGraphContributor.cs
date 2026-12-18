using System.Runtime.CompilerServices;
using Agentstration.Agents;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.SystemGraph;

internal sealed class AgentInformationGraphContributor(IResourceStore resources, IResourceIdentityCatalog identities) : ISystemGraphContributor
{
    public string Family => "agent-information";
    public SystemGraphContributorCoverage Coverage => new(Family, ["configured-knowledge", "reviewed-tool-selections", "configured-private-stores"],
        ["admitted-invocation-targets", "private-store-operation-mappings"]);

    public async IAsyncEnumerable<SystemGraphContribution> ReadAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var stored in ResourceSystemGraph.ReadAsync<AgentResource>(resources, scope, AgentResourceKinds.Agent, ct))
            if (stored.Value.Definition.Knowledge.Count > 0 || stored.Value.Definition.PrivateStores.Count > 0)
                yield return await ReadBindingsAsync(ResourceSystemGraph.Node(stored.Value), stored.Value.Definition.Knowledge, stored.Value.Definition.PrivateStores, ct);
        await foreach (var stored in ResourceSystemGraph.ReadAsync<AgentRevision>(resources, scope, AgentResourceKinds.AgentRevision, ct))
            if (stored.Value.Definition.Knowledge.Count > 0 || stored.Value.Definition.PrivateStores.Count > 0)
                yield return await ReadBindingsAsync(ResourceSystemGraph.Node(stored.Value), stored.Value.Definition.Knowledge, stored.Value.Definition.PrivateStores, ct);
    }

    private async Task<SystemGraphContribution> ReadBindingsAsync(SystemGraphNode agent, IReadOnlyList<RuntimeKnowledgeRequirement> requirements,
        IReadOnlyList<AgentPrivateStoreRequirement> privateStores, CancellationToken ct)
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
            builder.Link(SystemGraphIds.Definition(version.Uid), field + ".version", "agent-knowledge-version",
                selectedPublication: published.Version, expectedHash: version.Digest, viaNodeId: bindingId);
            var offer = binding.ToolOfferPublications.FirstOrDefault(value => value.Digest == requirement.ToolOfferDigest
                && value.BindingGeneration == binding.Generation && value.Version == version);
            if (offer is null) continue;
            foreach (var operation in requirement.Operations ?? [])
            {
                var selected = offer.Operations.FirstOrDefault(value => value.UnitUid == operation.UnitUid && value.Name == operation.Name);
                if (selected is null || selected.Contract.Source.Address.Kind != ToolResourceKinds.Tool) continue;
                var tool = selected.Contract.Source;
                var alias = AgentKnowledgeBindings.ToolAlias(requirement.Key, selected.UnitKey, selected.Name);
                await builder.PinAsync(tool.Uid, field + $".operations[{operation.UnitUid:D}:{operation.Name}]", ct, tool.Generation,
                    kind: "knowledge-tool-selection", address: tool.Address, viaNodeId: bindingId, label: alias,
                    selectedPublication: published.Version, bindingHash: offer.Digest);
            }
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
        return contribution with { Nodes = contribution.Nodes.Skip(1).ToArray() };
    }
}
