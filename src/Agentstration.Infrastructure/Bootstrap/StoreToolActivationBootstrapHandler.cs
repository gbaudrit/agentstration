using Agentstration.Asc.Abstractions;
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

internal sealed class StoreToolActivationBootstrapHandler(StoreProfileManagementService profiles, StoreBoundToolInvoker invoker,
    ToolManagementService tools, IResourceStore resources, IResourceGovernanceContext governance) : IBootstrapResourceHandler
{
    public string Kind => "StoreToolActivation";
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
        var tool = await ResolveToolAsync(address, version, definition.Operation, ct);
        return new(tool.Definition.Enabled ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Create);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var (address, definition) = Read(resource);
        var version = await VersionAsync(address, definition.Version, ct);
        var tool = await ResolveToolAsync(address, version, definition.Operation, ct);
        if (tool.Definition.Enabled) return BootstrapResourceApplyResult.Skipped;
        var versionTag = tool.ETag ?? throw new ResourceConcurrencyException("The selected Store Tool has no resource version.");
        using var authority = governance.Push(tool.Governance);
        _ = await tools.SetToolEnabledAsync(tool.Name, tool.Namespace, true, versionTag, ct);
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<StoreProfileVersionResource> VersionAsync(ScopedResourceAddress address, string version, CancellationToken ct) =>
        (await profiles.GetVersionAsync(address.ScopeRef, address.Namespace, address.Name, version, ct)).Value;

    private async Task<ToolResource> ResolveToolAsync(ScopedResourceAddress address, StoreProfileVersionResource version,
        StoreOperationRequirement operation, CancellationToken ct)
    {
        if (version.Snapshot.Implementation.Extension is not { } extension || extension.Provider.ScopeRef != ResourceScopeRef.Instance)
            throw new InvalidOperationException("bootstrap_store_tool_activation_requires_extension");
        var registration = (await resources.GetExactAsync<ExtensionRegistrationResource>(extension.Provider, ct))?.Value;
        var contract = await invoker.DescribeForActivationAsync(StoreProfileManagementService.Reference(version), operation,
            new(address.ScopeRef, address.Address), ct);
        if (registration is null || contract.Tool.ScopeRef != address.ScopeRef ||
            !BootstrapExtensionReferenceResolver.IsOwnedBy(contract.Tool, registration))
            throw new InvalidOperationException("bootstrap_store_tool_activation_owner_mismatch");
        return contract.Tool;
    }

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
