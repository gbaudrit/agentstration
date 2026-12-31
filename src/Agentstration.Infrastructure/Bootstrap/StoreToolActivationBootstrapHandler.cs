using Agentstration.Asc.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class StoreToolActivationBootstrapHandler(StoreProfileManagementService profiles, IStoreToolActivationContractReader invoker,
    ToolManagementService tools, IResourceStore resources) : IBootstrapResourceHandler
{
    internal const string ResourceKind = "StoreToolActivation";
    public string Kind => ResourceKind;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var (address, definition) = Read(resource);
        StoreProfileVersionResource version;
        try { version = await VersionAsync(address, definition.Version, ct); }
        catch (StoreException exception) when (exception.Code is "store_profile_not_found" or "store_profile_version_unavailable"
            && planning.TryGetDocument(address.Kind, address.Name, address.Namespace.Value, out var planned))
        {
            var profile = ResourceManifestSerializer.FromJson<StoreProfileBootstrapResourceHandler.Declaration>(planned.Definition.GetRawText());
            if (profile.Publish != definition.Version || !profile.Operations.Contains(definition.Operation))
                throw new InvalidOperationException("bootstrap_store_tool_activation_operation_unavailable");
            return WorkspaceBootstrapResource.Created(planning, Kind, resource.Metadata.Name, resource.Metadata.Namespace, resource);
        }
        var selected = await ResolveToolAsync(address, version, definition.Operation, ct);
        return new(selected.Value.Definition.Enabled ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Create);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var (address, definition) = Read(resource);
        var version = await VersionAsync(address, definition.Version, ct);
        var selected = await ResolveToolAsync(address, version, definition.Operation, ct);
        var tool = selected.Value;
        if (tool.Definition.Enabled) return BootstrapResourceApplyResult.Skipped;
        _ = await tools.SetToolEnabledAsync(tool.Name, tool.Namespace, true, selected.ETag, ct, owner: tool.ScopeRef);
        return BootstrapResourceApplyResult.Created;
    }

    internal async Task<BootstrapDeclarativePlanAction> InspectAsync(BootstrapStoreToolActivationRequest request, CancellationToken ct)
    {
        if (request.Profile.ScopeRef != ResourceScopeRef.Instance || request.Profile.Kind != StoreProfileKinds.Version
            || string.IsNullOrWhiteSpace(request.Profile.Name) || request.ProfileUid == Guid.Empty || string.IsNullOrWhiteSpace(request.ProfileDigest)
            || string.IsNullOrWhiteSpace(request.Operation) || AscStoreLifecycle.IsOperation(request.Operation)
            || request.OperationProfile == AscStoreLifecycle.Profile
            || (request.OperationProfile is not null || request.OperationProfileVersion is not null)
                && (string.IsNullOrWhiteSpace(request.OperationProfile) || string.IsNullOrWhiteSpace(request.OperationProfileVersion)))
            throw new InvalidOperationException("bootstrap_store_tool_activation_invalid");

        var profile = new StoreProfileVersionReference(request.Profile, request.ProfileUid, request.ProfileDigest);
        var version = (await resources.GetExactAsync<StoreProfileVersionResource>(profile.Address, ct))?.Value;
        if (version is null || StoreProfileManagementService.Reference(version) != profile
            || version.Snapshot.Implementation.Extension is not { } extension)
            throw new InvalidOperationException("bootstrap_store_tool_activation_profile_changed");

        var operation = new StoreOperationRequirement(request.Operation, request.OperationProfile, request.OperationProfileVersion);
        var contract = await invoker.DescribeForActivationAsync(profile, operation, new(version.Definition.ScopeRef, version.Definition.Address), ct);
        if (contract.Operation != operation || string.IsNullOrWhiteSpace(contract.MappingDigest))
            throw new InvalidOperationException("bootstrap_store_tool_activation_operation_unavailable");
        var selected = await VerifyActivationTargetAsync(resources, version, contract, ct);
        var tool = selected.Value;
        if (tool.Definition.Enabled)
            throw new InvalidOperationException("bootstrap_store_tool_activation_already_enabled");

        var provider = contract.Provider;
        var id = Agentstration.ResourceGraph.ResourceGraph.Id(new(request.Profile.ScopeRef, tool.Namespace, tool.Kind, tool.Name));
        return new(id, BootstrapDeclarativeActionKind.Update, tool.Address, tool.ScopeRef, null,
            new(tool.Uid, tool.Generation, selected.ETag, null), tool.Governance, [], ["selected"])
        {
            StoreToolActivation = new(request, extension.Provider, extension.ProviderUid, extension.ProviderGeneration,
                new(provider.Uid, provider.Generation, provider.ETag, null), contract.MappingDigest)
        };
    }

    internal Task ActivateApprovedAsync(StoreToolActivationProof proof, CancellationToken ct) => tools.ActivateStoreToolAsync(proof, ct);

    internal Task<StoreToolActivationReceipt?> ObserveApprovedAsync(StoreToolActivationProof proof, CancellationToken ct) =>
        tools.FindStoreToolActivationAsync(proof, ct);

    private async Task<StoreProfileVersionResource> VersionAsync(ScopedResourceAddress address, string version, CancellationToken ct) =>
        (await profiles.GetVersionAsync(address.ScopeRef, address.Namespace, address.Name, version, ct)).Value;

    private async Task<StoredResource<ToolResource>> ResolveToolAsync(ScopedResourceAddress address, StoreProfileVersionResource version,
        StoreOperationRequirement operation, CancellationToken ct)
    {
        if (version.Snapshot.Implementation.Extension is not { Provider.ScopeRef: var owner } || owner != ResourceScopeRef.Instance)
            throw new InvalidOperationException("bootstrap_store_tool_activation_requires_extension");
        var contract = await invoker.DescribeForActivationAsync(StoreProfileManagementService.Reference(version), operation,
            new(address.ScopeRef, address.Address), ct);
        return await VerifyActivationTargetAsync(resources, version, contract, ct);
    }

    internal static async Task<StoredResource<ToolResource>> VerifyActivationTargetAsync(IResourceStore resources,
        StoreProfileVersionResource version, StoreToolContract contract, CancellationToken ct)
    {
        var instance = ResourceScopeRef.Instance;
        if (version.ScopeRef != instance || version.Definition.ScopeRef != instance
            || version.Snapshot.Implementation.Extension is not { } extension || extension.Provider.ScopeRef != instance
            || extension.Provider.Kind != ExtensionKinds.ExtensionRegistration
            || contract.Profile != StoreProfileManagementService.Reference(version)) throw OwnerMismatch();
        var registration = (await resources.GetExactAsync<ExtensionRegistrationResource>(extension.Provider, ct))?.Value;
        if (registration is not { Definition.Enabled: true } || registration.ScopeRef != instance || registration.Address != extension.Provider.Address
            || registration.Uid == Guid.Empty || registration.Uid != extension.ProviderUid
            || registration.Generation < 1 || registration.Generation != extension.ProviderGeneration
            || string.IsNullOrWhiteSpace(registration.Definition.ExpectedExtensionId)) throw OwnerMismatch();

        var providerAddress = new ScopedResourceAddress(instance, registration.Namespace, ToolResourceKinds.ToolProvider, registration.Name);
        var provider = await resources.GetExactAsync<ToolProviderResource>(providerAddress, ct);
        var extensionReference = new ResourceReference(registration.Name, instance, registration.Namespace);
        if (!SameRevision(providerAddress, provider, contract.Provider, registration)
            || provider!.Value.Definition is not { Enabled: true, ProviderType: ToolProviderType.Aep, Aep: { } source }
            || source.Extension != extensionReference) throw OwnerMismatch();

        var toolAddress = new ScopedResourceAddress(instance, registration.Namespace, ToolResourceKinds.Tool, contract.Tool.Name);
        var tool = await resources.GetExactAsync<ToolResource>(toolAddress, ct);
        if (!SameRevision(toolAddress, tool, contract.Tool, registration) || !tool!.Value.SupportsActivation
            || tool.Value.Definition.Discovery?.Available != true || tool.Value.Definition.Provider != extensionReference
            || toolAddress.Name != ToolManagementService.ToolResourceName(registration.Name, tool.Value.Definition.ExternalId!))
            throw OwnerMismatch();
        return tool;
    }

    private static bool SameRevision<T>(ScopedResourceAddress address, StoredResource<T>? current, T resolved,
        ExtensionRegistrationResource registration) where T : Resource =>
        current is { Value: var value } && value.ScopeRef == address.ScopeRef && value.Address == address.Address
        && resolved.ScopeRef == address.ScopeRef && resolved.Address == address.Address
        && value.Uid != Guid.Empty && value.Uid == resolved.Uid && value.Generation > 0 && value.Generation == resolved.Generation
        && !string.IsNullOrWhiteSpace(current.ETag) && current.ETag == resolved.ETag
        && value.Governance.ManagedBy?.Kind == ResourceManagementAuthorityKind.ExtensionInstallation
        && BootstrapExtensionReferenceResolver.IsOwnedBy(value, registration);

    private static InvalidOperationException OwnerMismatch() => new("bootstrap_store_tool_activation_owner_mismatch");

    private static (ScopedResourceAddress Address, Declaration Definition) Read(BootstrapResourceDocument resource)
    {
        var definition = ResourceManifestSerializer.FromJson<Declaration>(resource.Definition.GetRawText());
        if (definition.Profile is null || definition.Profile.ScopeRef is { } scope && scope != ResourceScopeRef.Instance
            || definition.Operation is null || string.IsNullOrWhiteSpace(definition.Operation.Operation)
            || AscStoreLifecycle.IsOperation(definition.Operation.Operation) || definition.Operation.Profile == AscStoreLifecycle.Profile)
            throw new InvalidOperationException("bootstrap_store_tool_activation_invalid");
        SchemaManagementService.ValidatePublicationVersion(definition.Version);
        return (new(ResourceScopeRef.Instance, definition.Profile.Namespace ?? resource.Metadata.Namespace,
            StoreProfileKinds.Definition, definition.Profile.Name), definition);
    }

    private sealed record Declaration(ResourceReference Profile, string Version, StoreOperationRequirement Operation);
}
