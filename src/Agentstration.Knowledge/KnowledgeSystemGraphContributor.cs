using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeSystemGraphContributor(IResourceStore resources, IResourceIdentityCatalog identities) : ISystemGraphContributor
{
    public string Family => "knowledge";
    public SystemGraphContributorCoverage Coverage => new(Family, ["source-composition-input-pins", "knowledge-access-relay-source-identities", "snapshot-input-output-storage-generations", "snapshot-storage-type-connected-service-pins", "knowledge-publications-and-units", "exact-knowledge-bindings-and-ready-units", "projection-pins"], ["historical-flow-bindings-without-uids", "proposal-refresh-unavailable"]);
    public async IAsyncEnumerable<SystemGraphContribution> ReadAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var contribution in ReadInformationAsync(scope, ct)) yield return contribution;
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ProjectionResource>(resources, scope, KnowledgeResourceKinds.Projection, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Node(value) with { DisplayName = value.Definition.DisplayName };
            var builder = new SystemGraphContributionBuilder(node, identities);
            if (value.Definition.StructuredOutput is { } structured)
                await builder.PinAsync(structured.Destination.Uid, "definition.structuredOutput.destination", ct,
                    kind: "store-producer-output", address: structured.Destination.Address);
            if (value.Definition.Output is { } output)
                await builder.PinAsync(output.Storage.StorageUid, "definition.output.storage", ct,
                    output.Storage.Generation, address: output.Storage.Storage);
            if (value.Composition is { } composition)
                foreach (var input in composition.DataSources)
                {
                    await builder.PinAsync(input.DataSourceUid, $"composition.dataSources[{input.BindingName}]", ct, input.DataSourceGeneration);
                    if (input.ProfileUid is { } profileUid)
                        await builder.PinAsync(profileUid, $"composition.dataSources[{input.BindingName}].profile", ct,
                            version: input.ProfileVersion, generation: input.ProfileGeneration);
                }
            if (value.Definition.Orchestration is { VersionStrategy: Agentstration.Flows.FlowCallVersionStrategy.Exact, ResourceUid: { } uid, Version: { } version }) await builder.PinAsync(uid, "definition.orchestration", ct, version: version);
            foreach (var call in value.Definition.Transformations.Concat(value.Definition.Compositions.Values.SelectMany(value => value)))
            {
                if (call.Flow is { VersionStrategy: Agentstration.Flows.FlowCallVersionStrategy.Exact, ResourceUid: { } flowUid, Version: { } callVersion }) await builder.PinAsync(flowUid, "definition.compositions.flow", ct, version: callVersion);
                if (call.Function is { Uid: { } functionUid } function) await builder.PinAsync(functionUid, "definition.compositions.function", ct, version: function.Version);
            }
            yield return builder.Build();
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<KnowledgeSnapshotResource>(resources, scope, KnowledgeResourceKinds.KnowledgeSnapshot, ct))
        {
            var value = stored.Value;
            var node = ResourceSystemGraph.Publication(value, value.KnowledgeSourceUid, KnowledgeResourceKinds.Projection,
                value.KnowledgeSourceName, value.Name, value.RequestHash, ownerScope: value.KnowledgeSourceScopeRef, generation: value.KnowledgeSourceGeneration, publishedAt: value.PublishedAt)
                with
            {
                Identity = new(value.KnowledgeSourceUid, value.KnowledgeSourceScopeRef ?? scope, value.KnowledgeSourceNamespace,
                    KnowledgeResourceKinds.Projection, value.KnowledgeSourceName)
            };
            var builder = new SystemGraphContributionBuilder(node, identities);
            builder.PublicationOf(value.KnowledgeSourceUid);
            foreach (var input in value.ProjectionInputs)
            {
                await builder.PinAsync(input.DataSourceUid, $"projectionInputs[{input.BindingName}].source", ct, input.DataSourceGeneration);
                if (input.StorageInput is { } storage) await builder.PinAsync(storage.Storage.StorageUid, $"projectionInputs[{input.BindingName}].storage", ct, storage.Storage.Generation,
                    expectedHash: storage.Sha256, bindingHash: storage.Storage.BindingDigest, selectedPublication: storage.Version);
                // Acquisition/run evidence is operational provenance, not an executable adoption edge.
            }
            foreach (var artifact in value.Artifacts)
            {
                if (artifact.Content is { } content)
                {
                    await builder.PinAsync(content.Target.Storage.StorageUid, "artifacts.storage", ct, content.Target.Storage.Generation,
                        targetField: content.Document is { } document ? $"collections[{document.Publication.Target.CollectionUid:D}]" : null,
                        expectedHash: content.Sha256, bindingHash: content.Target.Storage.BindingDigest,
                        capabilityHash: content.Binding?.CapabilityDigest, selectedPublication: content.Version);
                    if (content.Binding is { } binding)
                    {
                        await builder.PinAsync(binding.Type.TypeUid, "artifacts.binding.storageType", ct, version: binding.Type.Version, expectedHash: binding.Type.ContractDigest,
                            bindingHash: binding.ManualMappingDigest);
                        if (binding.ConnectedService is { } service) await builder.PinAsync(service.ServiceUid, "artifacts.binding.connectedService", ct, service.Generation);
                        if (binding.ConnectedServiceType is { } type) await builder.PinAsync(type.TypeUid, "artifacts.binding.connectedServiceType", ct, version: type.Version);
                    }
                }
            }
            yield return builder.Build();
        }
        // Knowledge owns this exact generated relay encoding. Do not search arbitrary
        // Tool arguments or infer a source from names, mutable exposure state or history.
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ToolDefinitionVersionResource>(resources, scope, ToolResourceKinds.ToolDefinitionVersion, ct))
        {
            var publication = stored.Value;
            var bindings = publication.Definition.Bindings.OfType<LiteralToolArgumentBinding>().Where(binding => binding.Path == "/source").Take(2).ToArray();
            if (publication.Definition is not RelayToolDefinitionProperties
                || !publication.Metadata.Annotations.TryGetValue("agentstration.io/knowledge-source-uid", out var marker)
                || !Guid.TryParse(marker, out var uid)
                || bindings.Length != 1 || bindings[0].Value is not { ValueKind: JsonValueKind.Object } binding
                || !binding.TryGetProperty("uid", out var boundUid) || boundUid.ValueKind != JsonValueKind.String || !boundUid.TryGetGuid(out var expectedUid) || uid != expectedUid
                || !binding.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String
                || !binding.TryGetProperty("namespace", out var ns) || ns.ValueKind != JsonValueKind.String
                || !binding.TryGetProperty("scopeRef", out var owner) || owner.ValueKind != JsonValueKind.String) continue;
            var identity = await identities.GetIdentityByUidAsync(uid, ct);
            if (identity is null || identity.Kind != KnowledgeResourceKinds.Projection
                || identity.Name != name.GetString() || identity.Namespace.Value != ns.GetString() || identity.ScopeRef.Value != owner.GetString()) continue;
            var builder = new SystemGraphContributionBuilder(ResourceSystemGraph.Publication(publication, publication.DefinitionUid,
                ToolResourceKinds.ToolDefinition, publication.DefinitionName, publication.Definition.Version, publishedAt: publication.PublishedAt), identities);
            await builder.PinAsync(uid, "definition.bindings/source", ct, kind: "dynamic-dependency", resolution: "fixed-source-identity");
            yield return builder.Build();
        }
    }
}
