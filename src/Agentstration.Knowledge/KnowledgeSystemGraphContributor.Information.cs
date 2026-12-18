using System.Runtime.CompilerServices;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeSystemGraphContributor
{
    private async IAsyncEnumerable<SystemGraphContribution> ReadInformationAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var stored in ResourceSystemGraph.ReadAsync<KnowledgeResource>(resources, scope, KnowledgeKinds.Knowledge, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Node(value) with { DisplayName = value.Definition.DisplayName };
            yield return new([node], []);
            foreach (var unit in value.Definition.Units)
                if (value.UnitIdentities.TryGetValue(unit.Key, out var uid)) yield return ContainedUnit(node, uid, unit.Key, "KnowledgeUnit");
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<KnowledgeVersionResource>(resources, scope, KnowledgeKinds.Version, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Node(value, state: "publication", publication: value.Version, hash: value.Digest)
                with
            { DisplayName = $"{value.DisplayName} · {value.Version}" };
            yield return new([node], [new(SystemGraphIds.Definition(value.KnowledgeUid), node.Id, "knowledge-publication")])
            { BindingOwner = node.Identity, BindingOwnerNodeId = node.Id };
            foreach (var unit in value.Units) yield return ContainedUnit(node, unit.Uid, unit.Definition.Key, "KnowledgeUnit");
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<KnowledgeBindingResource>(resources, scope, KnowledgeKinds.Binding, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Node(value);
            yield return new([node], []);
            var version = await ExactVersionAsync(value.Definition.Version, ct);
            if (version is null) continue;
            yield return new([], [new(SystemGraphIds.Definition(version.Uid), node.Id, "knowledge-local-binding", "definition.version", "recorded-pin")])
            { BindingOwner = node.Identity, BindingOwnerNodeId = node.Id };
            var units = version.Units.ToDictionary(unit => unit.Uid);
            var activeOffer = value.ToolOfferPublications.FirstOrDefault(offer => offer.Digest == value.ActiveToolOffer
                && offer.BindingGeneration == value.Generation && offer.Version == value.Definition.Version);
            var offersByUnit = (activeOffer?.Operations ?? []).ToLookup(offer => offer.UnitUid);
            foreach (var configured in value.Definition.Units)
            {
                if (!units.TryGetValue(configured.UnitUid, out var unit)) continue;
                var part = Unit(node, unit.Uid, unit.Definition.Key, "KnowledgeBoundUnit");
                var builder = new SystemGraphContributionBuilder(part, identities);
                await AddUnitTargetsAsync(builder, configured.DataSource, configured.ExistingStore, configured.StoreProfile, ct);
                foreach (var offer in offersByUnit[unit.Uid])
                {
                    var tool = offer.Contract.Source;
                    if (tool.Address.Kind != ToolResourceKinds.Tool) continue;
                    await builder.PinAsync(tool.Uid, $"unit.operations[{offer.Name}]", ct, tool.Generation,
                        kind: "knowledge-tool-offer", address: tool.Address, label: offer.Name, bindingHash: activeOffer!.Digest);
                }
                var contribution = builder.Build();
                yield return ConfiguredUnit(contribution, node, part, version.Uid, unit.Uid);
            }
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<KnowledgeInstanceResource>(resources, scope, KnowledgeKinds.Instance, ct))
        {
            var value = stored.Value;
            // Resolution keys include invocation and initiator evidence. Project only the saved resource metadata.
            var node = ResourceSystemGraph.Node(value);
            var version = await ExactVersionAsync(value.Configuration.Version, ct);
            List<SystemGraphRelation> links = [];
            if (version is not null) links.Add(new(node.Id, SystemGraphIds.Definition(version.Uid), "knowledge-instance-version"));
            if (value.Binding.Kind == KnowledgeKinds.Binding
                && (await resources.GetExactAsync<KnowledgeBindingResource>(value.Binding, ct))?.Value is { } binding
                && binding.Uid == value.ResolutionKey.BindingUid)
                links.Add(new(SystemGraphIds.Definition(binding.Uid), node.Id, "knowledge-binding-instance"));
            yield return new([node], links) { BindingOwner = node.Identity, BindingOwnerNodeId = node.Id };
            if (version is null) continue;
            var units = version.Units.ToDictionary(unit => unit.Uid);
            foreach (var resolved in value.Units.Where(unit => unit.Ready))
            {
                if (!units.TryGetValue(resolved.UnitUid, out var unit)) continue;
                var part = Unit(node, unit.Uid, unit.Definition.Key, "KnowledgeBoundUnit");
                var builder = new SystemGraphContributionBuilder(part, identities);
                await AddUnitTargetsAsync(builder, resolved.DataSource, resolved.Store, null, ct);
                var contribution = builder.Build();
                yield return ConfiguredUnit(contribution, node, part, version.Uid, unit.Uid);
            }
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ProjectionResource>(resources, scope, ProjectionKinds.Projection, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Node(value) with { DisplayName = value.Definition.DisplayName };
            var builder = new SystemGraphContributionBuilder(node, identities);
            foreach (var input in value.Composition.DataSources)
                await builder.PinAsync(input.DataSourceUid, $"composition.dataSources[{input.BindingName}]", ct, input.DataSourceGeneration);
            if (value.Definition.StructuredOutput is { } structured)
                await builder.PinAsync(structured.Destination.Uid, "definition.structuredOutput.destination", ct,
                    kind: "store-producer-output", address: structured.Destination.Address);
            if (value.Definition.Output is { } output)
                await builder.PinAsync(output.Storage.StorageUid, "definition.output.storage", ct, output.Storage.Generation, address: output.Storage.Storage);
            yield return builder.Build();
        }
    }

    private async Task<KnowledgeVersionResource?> ExactVersionAsync(KnowledgeVersionReference reference, CancellationToken ct)
    {
        if (reference.Address.Kind != KnowledgeKinds.Version) return null;
        var version = (await resources.GetExactAsync<KnowledgeVersionResource>(reference.Address, ct))?.Value;
        return version is not null && version.Uid == reference.Uid && version.Digest == reference.Digest ? version : null;
    }

    private async Task AddUnitTargetsAsync(SystemGraphContributionBuilder builder, KnowledgeDataSourceReference? source,
        BorrowedStoreReference? store, StoreProfileVersionReference? profile, CancellationToken ct)
    {
        if (source is not null)
            await builder.PinAsync(source.Uid, "unit.dataSource", ct, source.Generation, address: source.Address);
        if (store is not null)
            await builder.PinAsync(store.Uid, "unit.store", ct, address: store.Address);
        if (profile is not null)
            await builder.PinAsync(profile.Uid, "unit.storeProfile", ct, kind: "store-provisioning-profile", expectedHash: profile.Digest, address: profile.Address);
    }

    private static SystemGraphNode Unit(SystemGraphNode owner, Guid uid, string key, string kind) =>
        new(UnitId(owner.Identity.ResourceUid, uid), owner.Identity, "recorded-knowledge-unit")
        { PartKind = kind, DisplayName = key };

    private static string UnitId(Guid ownerUid, Guid unitUid) => $"knowledge-unit:{ownerUid:D}:{unitUid:D}";

    private static SystemGraphContribution ConfiguredUnit(SystemGraphContribution contribution, SystemGraphNode owner,
        SystemGraphNode unit, Guid publicationUid, Guid unitUid) => contribution with
        {
            Relations =
        [
            new(owner.Id, unit.Id, "knowledge-unit"),
            new(unit.Id, UnitId(publicationUid, unitUid), SystemGraphRelationKinds.KnowledgeUnitCorrespondence),
            .. contribution.Relations
        ]
        };

    private static SystemGraphContribution ContainedUnit(SystemGraphNode owner, Guid uid, string key, string kind)
    {
        var part = Unit(owner, uid, key, kind);
        return new([part], [new(owner.Id, part.Id, "knowledge-unit")]) { BindingOwner = owner.Identity, BindingOwnerNodeId = owner.Id };
    }
}
