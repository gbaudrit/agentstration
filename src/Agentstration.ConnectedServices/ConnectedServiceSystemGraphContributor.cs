using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.ConnectedServices;

public sealed class ConnectedServiceSystemGraphContributor(IResourceStore resources, IResourceIdentityCatalog identities) : ISystemGraphContributor
{
    public string Family => "connected-services";
    public SystemGraphContributorCoverage Coverage => new(Family, ["type-publications-schema-digests", "operation-service-generations", "parameter-secret-logical-references", "declared-public-http-origins"], ["opaque-export-values-never-inspected"]);
    public async IAsyncEnumerable<SystemGraphContribution> ReadAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ConnectedServiceTypeResource>(resources, scope, ConnectedServiceResourceKinds.ConnectedServiceType, ct))
        {
            var value = stored.Value;
            yield return new([ResourceSystemGraph.Node(value)], []);
            foreach (var version in value.Definition.Versions)
            {
                var builder = new SystemGraphContributionBuilder(ResourceSystemGraph.Publication(value, value.Uid, value.Kind, value.Name,
                    version.Version, contractHash: version.SchemaDigest, hasNativeUid: false), identities);
                builder.PublicationOf(value.Uid);
                if (version.OperationDiscovery?.Flow is { } flow) await builder.PinAsync(flow.FlowUid, "versions.operationDiscovery.flow", ct, version: flow.Version);
                yield return builder.Build();
            }
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ConnectedServiceOperationTypeResource>(resources, scope, ConnectedServiceResourceKinds.ConnectedServiceOperationType, ct))
        {
            var value = stored.Value;
            yield return new([ResourceSystemGraph.Node(value)], []);
            foreach (var version in value.Definition.Versions)
            {
                var builder = new SystemGraphContributionBuilder(ResourceSystemGraph.Publication(value, value.Uid, value.Kind, value.Name,
                    version.Version, contractHash: version.SchemaDigest, hasNativeUid: false), identities);
                builder.PublicationOf(value.Uid);
                yield return builder.Build();
            }
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ConnectedServiceResource>(resources, scope, ConnectedServiceResourceKinds.ConnectedService, ct))
        {
            var value = stored.Value;
            var builder = new SystemGraphContributionBuilder(ResourceSystemGraph.Node(value) with { DisplayName = value.Definition.DisplayName }, identities);
            await builder.PinAsync(value.Definition.Type.TypeUid, "definition.type", ct, version: value.Definition.Type.Version);
            foreach (var binding in value.Definition.Bindings)
            {
                if (binding.Parameter is { } parameter) await builder.ValueReferenceAsync(new(parameter.ScopeRef, parameter.Address.Namespace, parameter.Address.Kind, parameter.Address.Name), $"definition.bindings[{binding.InputId}].parameter", ct);
                if (binding.Secret is { ScopeRef: { } owner } secret) await builder.ValueReferenceAsync(new(owner, secret.Address.Namespace, secret.Address.Kind, secret.Address.Name), $"definition.bindings[{binding.InputId}].secret", ct);
            }
            yield return builder.Build();
            await foreach (var endpoint in ReadExternalServicesAsync(value, ct)) yield return endpoint;
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ConnectedServiceOperationResource>(resources, scope, ConnectedServiceResourceKinds.ConnectedServiceOperation, ct))
        {
            var value = stored.Value;
            var builder = new SystemGraphContributionBuilder(ResourceSystemGraph.Node(value) with
            {
                DisplayName = string.IsNullOrWhiteSpace(value.Definition.DisplayName) ? value.Name : value.Definition.DisplayName,
                Evidence = ResourceSystemGraph.Node(value).Evidence! with { Hash = value.Definition.DefinitionDigest, Enabled = value.Enabled }
            }, identities);
            await builder.PinAsync(value.Definition.Service.ServiceUid, "definition.service", ct, value.Definition.Service.Generation);
            await builder.PinAsync(value.Definition.Type.TypeUid, "definition.type", ct, version: value.Definition.Type.Version);
            yield return builder.Build();
        }
    }

    private async IAsyncEnumerable<SystemGraphContribution> ReadExternalServicesAsync(ConnectedServiceResource service,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!service.Definition.Bindings.Any(binding => binding.Kind == ConnectedServiceBindingKind.Literal)) yield break;
        var reference = service.Definition.Type;
        var address = reference.Type.Resolve(service.Namespace, ConnectedServiceResourceKinds.ConnectedServiceType);
        var type = (await resources.GetByUidAsync<ConnectedServiceTypeResource>(reference.TypeUid, ct))?.Value;
        if (type is null || type.Uid != reference.TypeUid || type.ScopeRef is null || type.Kind != ConnectedServiceResourceKinds.ConnectedServiceType
            || type.Name != address.Name || type.Namespace != address.Namespace
            || reference.Type.ScopeRef is not { } owner || owner != type.ScopeRef) yield break;
        var versions = type.Definition.Versions.Where(value => value.Version == reference.Version && value.SchemaDigest == reference.SchemaDigest).Take(2).ToArray();
        if (versions.Length != 1) yield break;
        var version = versions[0];
        var inputs = version.Inputs.GroupBy(input => input.Id, StringComparer.Ordinal)
            .Where(group => group.Count() == 1).Select(group => group.Single())
            .Where(input => input.Protection == ConnectedServiceValueProtection.Standard
                && input.Type == ConnectedServiceValueType.Text && input.Format is "uri" or "url");
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            if (input.Id.Length > 100) continue;
            var bindings = service.Definition.Bindings.Where(binding => binding.InputId == input.Id).ToArray();
            if (bindings.Length != 1 || bindings[0] is not { Kind: ConnectedServiceBindingKind.Literal, Literal: { ValueKind: JsonValueKind.String } literal }) continue;
            var text = literal.GetString();
            if (text is null || text.Length > 4096 || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
                || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0) continue;
            // Never disclose userinfo, paths, query tokens or fragments, and never resolve values or invoke a provider.
            var origin = uri.GetLeftPart(UriPartial.Authority);
            var source = ResourceSystemGraph.Node(service);
            var id = $"external-service:{service.Uid:D}:{Uri.EscapeDataString(input.Id)}";
            var endpoint = source with
            {
                Id = id,
                State = "declared-external-service",
                DisplayName = uri.Authority,
                Evidence = null,
                ExternalService = new(origin, input.Id)
            };
            yield return new([endpoint], [new(source.Id, id, "declared-external-service", $"definition.bindings[{input.Id}]", "current-declaration")])
            {
                // The public URI classification and the declaring service both require binding inspection.
                BindingOwner = ResourceSystemGraph.Node(type).Identity,
                BindingOwnerNodeId = SystemGraphIds.Definition(type.Uid)
            };
        }
    }
}
