using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Bootstrap;

/// <summary>Resolves manifest references to physical identities before native type validation and persistence.</summary>
public sealed class BootstrapConnectedServiceTypeReferences(FlowService flows,
    ConnectedServiceOperationTypeManagementService operationTypes, IResourceAccessPolicyService access)
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    internal async Task<JsonElement> BindAsync(string kind, JsonElement definition, ResourceScopeRef owner,
        CancellationToken cancellationToken)
    {
        switch (kind)
        {
            case ConnectedServiceResourceKinds.ConnectedServiceType:
                var service = ConnectedServiceTypeManifestDefinition.Read<ConnectedServiceTypeProperties>(definition);
                if (!service.Versions.Any(version => version.OperationDiscovery is { } discovery &&
                    (discovery.Flow.FlowUid == Guid.Empty || discovery.ProducedTypes.Any(reference => reference.TypeUid == Guid.Empty))))
                    return definition;
                var serviceVersions = new List<ConnectedServiceTypeVersionDescriptor>(service.Versions.Count);
                foreach (var version in service.Versions)
                {
                    if (version.OperationDiscovery is not { } discovery)
                    {
                        serviceVersions.Add(version);
                        continue;
                    }
                    var flow = await BindFlowAsync(owner, discovery.Flow, cancellationToken);
                    var produced = new List<ConnectedServiceOperationTypeReference>(discovery.ProducedTypes.Count);
                    foreach (var reference in discovery.ProducedTypes)
                        produced.Add(await BindOperationAsync(owner, reference, cancellationToken));
                    serviceVersions.Add(version with { OperationDiscovery = discovery with { Flow = flow, ProducedTypes = produced } });
                }
                return JsonSerializer.SerializeToElement(service with { Versions = serviceVersions }, Json);
            case ConnectedServiceResourceKinds.ConnectedServiceOperationType:
                var operation = ConnectedServiceTypeManifestDefinition.Read<ConnectedServiceOperationTypeProperties>(definition);
                if (!operation.Versions.Any(version => version.Acquisition?.Flow.FlowUid == Guid.Empty)) return definition;
                var operationVersions = new List<ConnectedServiceOperationTypeVersionDescriptor>(operation.Versions.Count);
                foreach (var version in operation.Versions)
                    operationVersions.Add(version.Acquisition is { } acquisition
                        ? version with { Acquisition = acquisition with { Flow = await BindFlowAsync(owner, acquisition.Flow, cancellationToken) } }
                        : version);
                return JsonSerializer.SerializeToElement(operation with { Versions = operationVersions }, Json);
            default:
                return definition;
        }
    }

    private async Task<ConnectedServiceDiscoveryFlowReference> BindFlowAsync(ResourceScopeRef owner,
        ConnectedServiceDiscoveryFlowReference reference, CancellationToken cancellationToken)
    {
        if (reference.FlowUid != Guid.Empty) return reference;
        if (reference.Flow is not { Namespace: { } ns } flow || flow.ScopeRef is { } scope && scope != owner)
            throw Missing();
        var address = new ScopedResourceAddress(owner, ns, FlowResourceKinds.Flow, flow.Name);
        var exact = await BootstrapExistingDependencyResolver.ReadExactFlowPublicationAsync(flows, address, reference.Version, cancellationToken);
        if (exact is not { } pair || pair.Publication.Value.DefinitionHash != reference.DefinitionHash
            || pair.Publication.Value.Metadata.GetValueOrDefault(FlowMetadataKeys.Contract) != reference.Contract
            || !(await access.EvaluateReadOnlyAsync(new(pair.Flow.Uid, owner, ns, address.Kind), owner,
                ResourceAccessAction.Use, cancellationToken)).Allowed)
            throw Missing();
        return reference with { FlowUid = pair.Flow.Uid, Flow = flow with { ScopeRef = owner } };
    }

    private async Task<ConnectedServiceOperationTypeReference> BindOperationAsync(ResourceScopeRef owner,
        ConnectedServiceOperationTypeReference reference, CancellationToken cancellationToken)
    {
        if (reference.TypeUid != Guid.Empty) return reference;
        if (reference.Type is not { Namespace: { } ns } type || type.ScopeRef is { } scope && scope != owner)
            throw Missing();
        var stored = await operationTypes.GetExactAsync(owner, ns, type.Name, cancellationToken);
        if (stored is not { Value.Definition.Enabled: true } || stored.Value.Uid == Guid.Empty
            || !stored.Value.Definition.Versions.Any(version => version.Version == reference.Version && version.SchemaDigest == reference.SchemaDigest)
            || !(await access.EvaluateReadOnlyAsync(new(stored.Value.Uid, owner, ns, stored.Value.Kind, stored.Value.Generation), owner,
                ResourceAccessAction.Use, cancellationToken)).Allowed)
            throw Missing();
        return reference with { TypeUid = stored.Value.Uid, Type = type with { ScopeRef = owner } };
    }

    private static BootstrapApprovedPreflightException Missing() => new("bootstrap_connected_service_type_dependency_changed");
}
