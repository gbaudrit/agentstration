using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Agents;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Functions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Models;
using Agentstration.Parameters;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Schemas;
using Agentstration.Secrets;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;

namespace Agentstration.Web.Hosting;

internal sealed class BootstrapExistingDependencyResolver(IResourceStore store, IResourceAccessPolicyService access,
    DescendantResourceUseAuthorizer descendantUse, IResourceManifestBindingReferenceResolver bindings,
    IAgentResourceQueries agentRevisions, StoreProfileManagementService? storeProfiles = null,
    FlowService? flows = null, IFlowDiscoveryPolicy? flowCatalogue = null) : IResourceGraphExternalResolver
{
    private static readonly JsonElement LegacyBuiltInHttpType = JsonSerializer.SerializeToElement(new
    {
        resourceRef = new
        {
            name = ConnectedServicePlatformResourceProvisioner.HttpTypeName,
            @namespace = ResourceNamespace.Default.Value,
            scopeRef = ResourceScopeRef.Instance.Value,
            version = ConnectedServicePlatformResourceProvisioner.HttpTypeVersion
        }
    });

    internal async Task<BootstrapResourceDocument> BindLegacyBuiltInTypeAsync(BootstrapResourceDocument document,
        ResourceScopeRef consumerScope, CancellationToken cancellationToken)
    {
        var type = ResourceGraphNativeReference.Field(document.Definition, "type");
        if (document.Kind != ConnectedServiceResourceKinds.ConnectedService || type.ValueKind != JsonValueKind.Object
            || !JsonElement.DeepEquals(type, LegacyBuiltInHttpType))
            return document;

        var address = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default,
            ConnectedServiceResourceKinds.ConnectedServiceType, ConnectedServicePlatformResourceProvisioner.HttpTypeName);
        var version = ConnectedServicePlatformResourceProvisioner.HttpTypeVersion;
        var lookup = new ResourceGraphLookup(new(consumerScope, document.Metadata.Namespace, document.Kind, document.Metadata.Name),
            address.Kind, new(new(address.Name, address.ScopeRef, address.Namespace), version), [address.ScopeRef]);
        try
        {
            var stored = await store.GetExactAsync<ConnectedServiceTypeResource>(address, cancellationToken);
            if (stored is not { Value.Definition.Enabled: true } || string.IsNullOrWhiteSpace(stored.ETag)
                || stored.Value.Definition.Versions.SingleOrDefault(item => item.Version == version) is not { } publication
                || !BuiltinHttpOperation.Owns(stored.Value, publication)
                || !await descendantUse.CanUseAsync(address.ScopeRef, consumerScope, stored.Value.Definition.UsePolicy, cancellationToken)
                || await AuthorizedAsync(stored, lookup, address, [version], cancellationToken) is null)
                return document;

            var definition = JsonNode.Parse(document.Definition.GetRawText())!.AsObject();
            definition["type"] = JsonSerializer.SerializeToNode(new ConnectedServiceTypeReference
            {
                Type = lookup.Reference.Resource,
                TypeUid = stored.Value.Uid,
                Version = version,
                SchemaDigest = publication.SchemaDigest
            }, JsonSerializerOptions.Web);
            return document with { Definition = JsonSerializer.SerializeToElement(definition) };
        }
        catch (Exception exception) when (exception is AuthorizationDeniedException or ResourceScopeAccessDeniedException)
        {
            return document;
        }
    }

    public async Task<ResourceGraphExternalTarget?> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken)
    {
        ResourceGraphExternalTarget? resolved = null;
        var owner = lookup.Reference.Resource.ScopeRef
            ?? (DefaultsToConsumer(lookup.Consumer.Kind, lookup.TargetKind) ? lookup.Consumer.ScopeRef : (ResourceScopeRef?)null);
        foreach (var scope in lookup.VisibleScopes.Where(scope => owner is null || scope == owner).Distinct())
        {
            var address = new ScopedResourceAddress(scope, lookup.Reference.Resource.Namespace ?? lookup.Consumer.Namespace,
                lookup.TargetKind, lookup.Reference.Resource.Name);
            ResourceGraphExternalTarget? candidate;
            try
            {
                candidate = await ResolveExactAsync(lookup, address, cancellationToken);
            }
            catch (Exception exception) when (exception is AuthorizationDeniedException or ResourceScopeAccessDeniedException)
            {
                continue;
            }
            if (candidate is null) continue;
            if (resolved is not null)
                throw new ResourceGraphExternalAmbiguousException();
            resolved = candidate;
        }
        return resolved;
    }

    internal static bool DefaultsToConsumer(string consumerKind, string targetKind) => targetKind == StoreProfileKinds.Definition
        || consumerKind == StoreProfileKinds.Definition && targetKind == StorageResourceKinds.Storage;

    private async Task<ResourceGraphExternalTarget?> ResolveExactAsync(ResourceGraphLookup lookup, ScopedResourceAddress address,
        CancellationToken cancellationToken)
    {
        var reference = lookup.Reference;
        // Retained actions recheck the approved UID, generation and ETag at their caller.
        var typePin = reference.TypePin;
        switch (address.Kind)
        {
            case ParameterResourceKinds.Parameter:
            case SecretResourceKinds.Secret:
            case ToolResourceKinds.Tool:
            case ToolResourceKinds.ToolProvider:
                var native = await bindings.ResolveAsync(lookup.Consumer, new(address.ScopeRef, address.Namespace, address.Kind,
                    address.Name, lookup.Reference.Version), cancellationToken);
                return native is not null ? new(address, new(native.Uid, native.Generation, native.ETag, native.Version), []) : null;
            case ConnectedServiceResourceKinds.ConnectedServiceType:
                if (typePin is not null && !IsExactTypePin(reference, address)) return null;
                var service = await store.GetExactAsync<ConnectedServiceTypeResource>(address, cancellationToken);
                if (service is not { Value.Definition.Enabled: true }
                    || typePin is not null && (reference.Uid is { } serviceUid && service.Value.Uid != serviceUid
                        || string.IsNullOrWhiteSpace(service.ETag)
                        || !service.Value.Definition.Versions.Any(version => version.Version == reference.Version
                            && version.SchemaDigest == typePin.SchemaDigest
                            && (reference.Uid is not null || ConnectedServiceTypeResourceGraphFamily.PortablePin(version) == typePin)))
                    || !await descendantUse.CanUseAsync(address.ScopeRef, lookup.Consumer.ScopeRef, service.Value.Definition.UsePolicy, cancellationToken))
                    return null;
                return await AuthorizedAsync(service, lookup, address, service.Value.Definition.Versions.Select(value => value.Version).ToArray(), cancellationToken);
            case ConnectedServiceResourceKinds.ConnectedService:
                var connection = await store.GetExactAsync<ConnectedServiceResource>(address, cancellationToken);
                return connection is { Value.Definition.Enabled: true }
                    ? await AuthorizedAsync(connection, lookup, address, [], cancellationToken) : null;
            case ConnectedServiceResourceKinds.ConnectedServiceOperationType:
                var operationType = await store.GetExactAsync<ConnectedServiceOperationTypeResource>(address, cancellationToken);
                if (operationType is not { Value.Definition.Enabled: true }
                    || reference.Uid is { } operationTypeUid && operationType.Value.Uid != operationTypeUid
                    || !operationType.Value.Definition.Versions.Any(version => version.Version == reference.Version
                        && (typePin is null || version.SchemaDigest == typePin.SchemaDigest))
                    || !await descendantUse.CanUseAsync(address.ScopeRef, lookup.Consumer.ScopeRef,
                        operationType.Value.Definition.UsePolicy, cancellationToken)) return null;
                return await AuthorizedAsync(operationType, lookup, address,
                    operationType.Value.Definition.Versions.Select(version => version.Version).ToArray(), cancellationToken);
            case ConnectedServiceResourceKinds.ConnectedServiceOperation:
                var operation = await store.GetExactAsync<ConnectedServiceOperationResource>(address, cancellationToken);
                return operation is { Value.Enabled: true }
                    ? await AuthorizedAsync(operation, lookup, address, [], cancellationToken) : null;
            case StorageResourceKinds.Storage:
                var backend = await store.GetExactAsync<StorageResource>(address, cancellationToken);
                return backend is { Value.Definition.Enabled: true }
                    ? await AuthorizedAsync(backend, lookup, address, [], cancellationToken) : null;
            case StorageResourceKinds.StorageType:
                if (typePin is not null && (!IsExactTypePin(reference, address) || string.IsNullOrWhiteSpace(typePin.ContractDigest))) return null;
                var storage = await store.GetExactAsync<StorageTypeResource>(address, cancellationToken);
                if (storage is not { Value.Definition.Enabled: true }
                    || typePin is not null && (reference.Uid is { } storageUid && storage.Value.Uid != storageUid
                        || string.IsNullOrWhiteSpace(storage.ETag)
                        || !storage.Value.Definition.Versions.Any(version => version.Version == reference.Version
                            && version.SchemaDigest == typePin.SchemaDigest
                            && StorageDigests.Schema(version.ConfigurationSchema) == typePin.SchemaDigest
                            && (reference.Uid is not null ? version.ContractDigest == typePin.ContractDigest
                                : StorageTypeResourceGraphFamily.PortablePin(version) == typePin)))
                    || !await descendantUse.CanUseAsync(address.ScopeRef, lookup.Consumer.ScopeRef, storage.Value.Definition.UsePolicy, cancellationToken))
                    return null;
                return await AuthorizedAsync(storage, lookup, address, storage.Value.Definition.Versions.Select(value => value.Version).ToArray(), cancellationToken);
            case FunctionResourceKinds.TransformationFunction:
                var function = await store.GetExactAsync<TransformationFunctionResource>(address, cancellationToken);
                return function is { Value.Definition.Enabled: true }
                    ? await AuthorizedAsync(function, lookup, address, function.Value.Definition.Versions.Select(value => value.Version).ToArray(), cancellationToken)
                    : null;
            case FlowResourceKinds.Flow:
                return await ResolveFlowPublicationAsync(lookup, address, cancellationToken);
            case StoreProfileKinds.Definition:
            case StoreProfileKinds.Version:
                return await ResolveStoreProfileAsync(lookup, address, cancellationToken);
            case SecretResourceKinds.Vault:
                return await AuthorizedAsync(await store.GetExactAsync<VaultResource>(address, cancellationToken), lookup, address, [], cancellationToken);
            case AgentResourceKinds.Agent:
                var agent = await store.GetExactAsync<AgentResource>(address, cancellationToken);
                if (agent is null) return null;
                var publications = Array.Empty<string>();
                var version = lookup.Reference.Version;
                if (version is not null && long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
                    && await agentRevisions.FindRevisionAsync(agent.Value.Uid, generation, cancellationToken) is { } revision
                    && revision.Value.ScopeRef == address.ScopeRef && revision.Value.AgentUid == agent.Value.Uid
                    && revision.Value.AgentVersion.ToString(CultureInfo.InvariantCulture) == version)
                    publications = [version];
                return await AuthorizedAsync(agent, lookup, address, publications, cancellationToken);
            case RuntimeProfileResourceKinds.RuntimeProfile:
                return await AuthorizedAsync(await store.GetExactAsync<RuntimeProfileResource>(address, cancellationToken), lookup, address, [], cancellationToken);
            case ModelResourceKinds.ModelProfile:
                return await AuthorizedAsync(await store.GetExactAsync<ModelProfileResource>(address, cancellationToken), lookup, address, [], cancellationToken);
            case ModelResourceKinds.ModelProvider:
                return await AuthorizedAsync(await store.GetExactAsync<ModelProviderResource>(address, cancellationToken), lookup, address, [], cancellationToken);
            default:
                return null;
        }
    }

    private static bool IsExactTypePin(ResourceGraphReference reference, ScopedResourceAddress address) =>
        reference.Resource.ScopeRef == address.ScopeRef
        && (reference.Uid is { } uid ? uid != Guid.Empty : reference.InConsumerScope && !string.IsNullOrWhiteSpace(reference.TypePin?.ContractDigest))
        && !string.IsNullOrWhiteSpace(reference.Version) && !string.IsNullOrWhiteSpace(reference.TypePin?.SchemaDigest);

    private async Task<ResourceGraphExternalTarget?> ResolveFlowPublicationAsync(ResourceGraphLookup lookup, ScopedResourceAddress address,
        CancellationToken cancellationToken)
    {
        if (flowCatalogue is null || lookup.Reference.Resource.ScopeRef != address.ScopeRef
            || lookup.Reference.Version is not { Length: > 0 and <= 128 } version
            || await ReadExactFlowPublicationAsync(flows, address, version, cancellationToken) is not { } exact
            || lookup.Reference.Uid is { } expected && exact.Flow.Uid != expected)
            return null;

        var identity = new ResourceAccessIdentity(exact.Flow.Uid, address.ScopeRef, address.Namespace, address.Kind);
        var decision = await access.EvaluateReadOnlyAsync(identity, lookup.Consumer.ScopeRef, ResourceAccessAction.Use, cancellationToken);
        if (!decision.Allowed || (await flowCatalogue.FindUnlistedFlowsAsync([exact.Flow.Uid], cancellationToken)).Contains(exact.Flow.Uid))
            return null;
        var candidate = FlowPublicationCandidate.Create(exact.Flow, version);
        if ((await flowCatalogue.FindUnlistedPublicationsAsync([candidate], cancellationToken)).Contains(candidate)) return null;
        return new(address, new(exact.Flow.Uid, null, exact.Publication.ETag, version), [version]);
    }

    internal static async Task<(FlowResource Flow, StoredFlowVersion Publication)?> ReadExactFlowPublicationAsync(FlowService? flows,
        ScopedResourceAddress address, string version, CancellationToken cancellationToken)
    {
        if (flows is null) return null;
        var id = new FlowId(address.Name, address.Namespace);
        var flow = await flows.GetExactAsync(address.ScopeRef, id, cancellationToken);
        if (flow is not { Value: { Enabled: true } definition } || definition.Uid == Guid.Empty
            || definition.ScopeRef != address.ScopeRef || definition.Id != id || definition.Name != address.Name)
            return null;
        var publication = await flows.GetVersionExactAsync(address.ScopeRef, id, version, cancellationToken);
        return publication is not null && publication.Value.ScopeRef == address.ScopeRef
            && publication.Value.FlowId == id && publication.Value.Version == version && publication.Value.ResourceUid == definition.Uid
            && !string.IsNullOrWhiteSpace(publication.ETag) ? (definition, publication) : null;
    }

    private async Task<ResourceGraphExternalTarget?> ResolveStoreProfileAsync(ResourceGraphLookup lookup, ScopedResourceAddress address,
        CancellationToken cancellationToken)
    {
        if (storeProfiles is null || lookup.Reference.Version is not { Length: > 0 } version) return null;
        var physical = address.Kind == StoreProfileKinds.Version;
        try
        {
            var stored = physical ? await store.GetExactAsync<StoreProfileVersionResource>(address, cancellationToken)
                : await storeProfiles.GetVersionAsync(address.ScopeRef, address.Namespace, address.Name, version, cancellationToken);
            if (stored is null || stored.Value.Version != version || stored.Value.ScopeRef != address.ScopeRef
                || stored.Value.Namespace != address.Namespace || stored.Value.Kind != StoreProfileKinds.Version
                || stored.Value.Uid == Guid.Empty || stored.Value.Generation < 1 || string.IsNullOrWhiteSpace(stored.ETag)) return null;
            var publication = StoreProfileManagementService.Reference(stored.Value);
            if (physical ? publication.Address != address : stored.Value.Definition != address) return null;
            await storeProfiles.ResolveAsync(publication, new(lookup.Consumer.ScopeRef, lookup.Consumer.Address), cancellationToken);
            return new(address, new(stored.Value.Uid, stored.Value.Generation, stored.ETag, version), [version])
            { PublicationAddress = physical ? null : publication.Address };
        }
        catch (Exception exception) when (exception is StoreException or StorageException or SchemaValidationException)
        {
            return null;
        }
    }

    private async Task<ResourceGraphExternalTarget?> AuthorizedAsync<T>(StoredResource<T>? stored, ResourceGraphLookup lookup,
        ScopedResourceAddress address, IReadOnlyList<string> publications, CancellationToken cancellationToken) where T : Resource
    {
        if (stored is null) return null;
        var resource = stored.Value;
        if (resource.ScopeRef != address.ScopeRef || resource.Address != address.Address || resource.Uid == Guid.Empty || resource.Generation < 1)
            return null;
        var identity = new ResourceAccessIdentity(resource.Uid, address.ScopeRef, address.Namespace, address.Kind, resource.Generation);
        var decision = await access.EvaluateReadOnlyAsync(identity, lookup.Consumer.ScopeRef, ResourceAccessAction.Use, cancellationToken);
        var version = lookup.Reference.Version is { } selected && publications.Contains(selected, StringComparer.Ordinal) ? selected : null;
        return decision.Allowed ? new(address, new(resource.Uid, resource.Generation, stored.ETag, version), publications) : null;
    }
}
