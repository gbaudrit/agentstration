using System.Globalization;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Models;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<IReadOnlyList<BootstrapApprovedPackDeployment>> ReviewPackVariantChangesAsync(
        BootstrapProfileSelection selection, ResourceScopeRef workspace, Guid actor,
        BootstrapCompositionDependencyEvidence dependencies,
        IReadOnlyList<BootstrapApprovedPackDeployment> deployments, CancellationToken cancellationToken)
    {
        var candidates = await bootstrap.PreparePackVariantModelsAsync(selection, workspace, actor, cancellationToken);
        var result = new List<BootstrapApprovedPackDeployment>(deployments.Count);
        foreach (var deployment in deployments)
        {
            if (deployment.VariantComparison is not { ModelChanges: { Count: > 0 } changes } comparison)
            {
                result.Add(deployment);
                continue;
            }

            var activeState = await packApplication!.ReadActiveVariantStateAsync(deployment, workspace, cancellationToken);
            var resolved = new List<BootstrapPackVariantModelChange>(changes.Count);
            foreach (var change in changes)
            {
                var previous = change.Active is { } active
                    ? await store.GetExactAsync<ModelProfileResource>(ActiveModelAddress(activeState, ModelAddress(active.ModelProfile, workspace)), cancellationToken)
                    : null;
                var requested = change.Requested is { } candidate
                    ? candidates.GetValueOrDefault((change.Profile, ModelAddress(candidate.ModelProfile, workspace)))
                    : null;
                resolved.Add(change with
                {
                    ActiveModel = previous is null ? null
                        : await ObserveVariantModelAsync(previous.Value, change.Role, Stamp(previous, previous.Value.Address, workspace), cancellationToken),
                    RequestedModel = requested is null ? null
                        : await ObserveVariantModelAsync(requested, change.Role, null, cancellationToken)
                });
            }

            var roots = changes.SelectMany(change => new[] { change.Active, change.Requested }).OfType<BootstrapPackVariantModelBinding>()
                .Select(binding => ModelAddress(binding.ModelProfile, workspace)).ToHashSet();
            roots.UnionWith(resolved.Where(item => item.ActiveModel?.ProfileRevision is not null).Select(item => item.ActiveModel!.ProfileRevision!.Address));
            var affected = await ReadVariantConsumersAsync(activeState, workspace, roots, dependencies, cancellationToken);
            result.Add(deployment with { VariantComparison = comparison with { ModelChanges = resolved, AffectedConsumers = affected } });
        }
        return result;
    }

    private async Task<BootstrapPackVariantResolvedModel?> ObserveVariantModelAsync(ModelProfileResource definition,
        BootstrapModelRole role, BootstrapPackVariantNativeRevision? profileRevision, CancellationToken cancellationToken)
    {
        var resolution = await bootstrap.ResolvePackVariantModelAsync(definition, cancellationToken);
        if (resolution is null) return null;
        var provider = resolution.Provider;
        BootstrapPackVariantNativeRevision? providerRevision = null;
        BootstrapPackVariantNativeRevision? modelRevision = null;
        BootstrapPackVariantNativeRevision? extensionRevision = null;
        var processing = "notDeclared";
        if (provider is not null)
        {
            // The profile resolver has already authorized use of this exact provider from the Workspace.
            using var system = scopes.PushSystem();
            var owner = provider.ScopeRef ?? ResourceScopeRef.Instance;
            var address = new ScopedResourceAddress(owner, provider.Namespace, ModelResourceKinds.ModelProvider, provider.Name);
            var stored = await store.GetExactAsync<ModelProviderResource>(address, cancellationToken);
            if (stored?.Value.Uid == provider.Uid && stored.Value.Definition.ContributionId == provider.ContributionId)
                providerRevision = Stamp(stored, address.Address, owner);
            if (resolution.Model?.ResourceName is { } name)
            {
                var modelAddress = new ScopedResourceAddress(owner, provider.Namespace, ModelResourceKinds.Model, name);
                var model = await store.GetExactAsync<ModelResource>(modelAddress, cancellationToken);
                if (model?.Value.Definition is { } observed && observed.ProviderUid == provider.Uid
                    && observed.ExternalId == resolution.Model.Name && observed.Observation.State == ModelObservationState.Available)
                    modelRevision = Stamp(model, modelAddress.Address, owner);
            }
            if ((provider.Extension.ScopeRef ?? provider.ExtensionScopeRef) is { } extensionOwner)
            {
                var extensionAddress = new ScopedResourceAddress(extensionOwner, provider.Extension.Namespace ?? provider.Namespace,
                    ExtensionKinds.ExtensionRegistration, provider.Extension.Name);
                var extension = await store.GetExactAsync<ExtensionRegistrationResource>(extensionAddress, cancellationToken);
                if (extension is not null && extension.Value.Uid == provider.ExtensionRegistrationUid
                    && extension.Value.Definition.Endpoint == provider.Endpoint)
                {
                    extensionRevision = Stamp(extension, extensionAddress.Address, extensionOwner);
                    if (extension.Value.Definition.ExpectedExtensionId == "Agentstration.Extensions.Foundry")
                        processing = "remote";
                }
            }
        }
        var supported = BootstrapVariantSelection.SupportsRole(role, resolution)
            && providerRevision is not null && modelRevision is not null && extensionRevision is not null;
        return new(definition.Definition.Model.Name, definition.Definition.Output.Format.ToString(), resolution.Status,
            processing, resolution.EffectiveCapabilities?.Tools.Support.ToString(), resolution.EffectiveCapabilities?.StructuredOutput.Support.ToString(),
            supported, provider?.ContributionId, provider?.Endpoint.IsLoopback, profileRevision, providerRevision, modelRevision, extensionRevision);
    }

    private async Task<IReadOnlyList<BootstrapPackVariantConsumerRevision>> ReadVariantConsumersAsync(
        PackDeploymentActivation activation, ResourceScopeRef workspace,
        HashSet<ScopedResourceAddress> roots, BootstrapCompositionDependencyEvidence dependencies,
        CancellationToken cancellationToken)
    {
        var inventory = activation.Profiles.SelectMany(item => item.ManagedInventory)
            .Where(item => item.Native.ScopeRef == workspace).ToDictionary(item => NativeVariantAddress(item.Native), item => item.Native);
        var edges = dependencies.Edges.Where(edge => edge.TargetAddress is not null && edge.Consumer.ScopeRef == workspace)
            .Select(edge => (Target: edge.TargetAddress!.Value, Consumer: edge.Consumer)).ToHashSet();
        foreach (var (address, recorded) in inventory.Where(item => item.Key.Kind == AgentResourceKinds.Agent))
        {
            var revision = await ReadVariantAgentPublicationAsync(address, recorded.Uid, recorded.Generation, cancellationToken);
            if (revision?.Value.Definition.ModelProfilePin is { } model)
                edges.Add((new(model.ScopeRef, model.Namespace, model.Kind, model.Name), address));
        }

        var consumers = edges.ToLookup(edge => edge.Target, edge => edge.Consumer);
        var affected = new HashSet<ScopedResourceAddress>(roots);
        var pending = new Queue<ScopedResourceAddress>(roots);
        while (pending.TryDequeue(out var target))
            foreach (var consumer in consumers[target])
                if (affected.Add(consumer)) pending.Enqueue(consumer);

        var result = new List<BootstrapPackVariantConsumerRevision>();
        foreach (var (address, recorded) in inventory)
        {
            if (!affected.Contains(address) || roots.Contains(address)) continue;
            var current = await ReadPlanResourceAsync(address, cancellationToken);
            if (current?.Revision.Uid != recorded.Uid || current.Revision.ETag != recorded.ETag)
                throw new DeclarativeBootstrapException("bootstrap_pack_variant_consumer_changed");
            var incoming = edges.Where(edge => edge.Consumer == address && affected.Contains(edge.Target))
                .Select(edge => edge.Target).OrderBy(item => item.ToString(), StringComparer.Ordinal).ToArray();
            var publication = await ReadVariantConsumerPublicationAsync(address, current.Revision, cancellationToken);
            result.Add(new(address, current.Revision, publication, incoming)
            {
                ProposedPublicationVersion = await ProposeVariantConsumerPublicationAsync(address, current.Revision,
                    publication, cancellationToken),
                RequiresReferenceUpdate = address.Kind == "Projection" && incoming.Any(item => item.Kind == FlowResourceKinds.Flow)
            });
        }
        return result.OrderBy(item => item.Address.ToString(), StringComparer.Ordinal).ToArray();
    }

    private async Task<BootstrapPackVariantNativeRevision?> ReadVariantConsumerPublicationAsync(ScopedResourceAddress address,
        BootstrapCompositionDependencyRevision current, CancellationToken cancellationToken)
    {
        if (address.Kind == AgentResourceKinds.Agent && current.Generation is { } generation)
        {
            var stored = await ReadVariantAgentPublicationAsync(address, current.Uid, generation, cancellationToken);
            return stored is null ? null : Stamp(stored, stored.Value.Address, address.ScopeRef);
        }

        if (address.Kind != FlowResourceKinds.Flow || planFlows is null) return null;
        var flow = await planFlows.GetExactAsync(address.ScopeRef, new(address.Name, address.Namespace), cancellationToken);
        if (flow?.Value.Uid != current.Uid || flow.ETag != current.ETag || flow.Value.ActiveVersion is not { } version)
            return null;
        var publication = await BootstrapExistingDependencyResolver.ReadExactFlowPublicationAsync(planFlows, address, version, cancellationToken);
        return publication is { } match
            ? new(address, new(current.Uid, null, match.Publication.ETag, version)) : null;
    }

    private async Task<StoredResource<AgentRevision>?> ReadVariantAgentPublicationAsync(ScopedResourceAddress address, Guid uid,
        long generation, CancellationToken cancellationToken)
    {
        var revision = new ScopedResourceAddress(address.ScopeRef, address.Namespace,
            AgentResourceKinds.AgentRevision, AgentRevision.NameFor(address.Name, generation));
        var stored = await store.GetExactAsync<AgentRevision>(revision, cancellationToken);
        if (stored?.Value.AgentUid != uid)
            stored = await store.GetExactAsync<AgentRevision>(revision with { Name = AgentRevision.NameFor(address.Name, generation, uid) }, cancellationToken);
        return stored?.Value.AgentUid == uid && stored.Value.AgentVersion == generation ? stored : null;
    }

    private static ScopedResourceAddress ModelAddress(ResourceReference profile, ResourceScopeRef workspace) =>
        new(workspace, profile.Namespace ?? ResourceNamespace.Default, ModelResourceKinds.ModelProfile, profile.Name);

    private static ScopedResourceAddress NativeVariantAddress(ResourceIdentitySnapshot value) =>
        new(value.ScopeRef, value.Namespace, value.Kind, value.Name);

    private static ScopedResourceAddress ActiveModelAddress(PackDeploymentActivation activation, ScopedResourceAddress declared) =>
        activation.VariantModels?.SingleOrDefault(item => item.Declared == declared) is { } binding
            ? NativeVariantAddress(binding.Selected) : declared;

    private static BootstrapPackVariantNativeRevision Stamp<T>(StoredResource<T> stored, ResourceAddress address, ResourceScopeRef scope)
        where T : Resource =>
        new(new(scope, address.Namespace, address.Kind, address.Name), new(stored.Value.Uid, stored.Value.Generation, stored.ETag, null));

    private async Task<string?> ProposeVariantConsumerPublicationAsync(ScopedResourceAddress address,
        BootstrapCompositionDependencyRevision current, BootstrapPackVariantNativeRevision? publication, CancellationToken cancellationToken)
    {
        if (publication is null) return null;
        if (address.Kind == AgentResourceKinds.Agent && current.Generation is > 0 and < long.MaxValue)
        {
            var generation = current.Generation.Value + 1;
            var successor = new ScopedResourceAddress(address.ScopeRef, address.Namespace, AgentResourceKinds.AgentRevision,
                AgentRevision.NameFor(address.Name, generation));
            return await store.GetExactAsync<AgentRevision>(successor, cancellationToken) is null
                ? generation.ToString(CultureInfo.InvariantCulture) : null;
        }
        if (address.Kind != FlowResourceKinds.Flow || planFlows is null || publication.Revision.Version is not { } source
            || !Version.TryParse(source, out var version) || version.Build is < 0 or int.MaxValue || version.Revision >= 0
            || version.ToString() != source)
            return null;
        var proposed = new Version(version.Major, version.Minor, version.Build + 1).ToString();
        return await planFlows.GetVersionExactAsync(address.ScopeRef, new(address.Name, address.Namespace), proposed, cancellationToken) is null
            ? proposed : null;
    }
}
