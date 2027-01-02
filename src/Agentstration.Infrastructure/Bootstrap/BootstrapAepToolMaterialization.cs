using Agentstration.Aep.Client;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Agentstration.Web.Hosting;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class BootstrapAepToolMaterialization(IResourceStore store,
    ToolManagementService tools, IResourceGovernanceContext governance)
{
    private const string Profile = "aep-tool";

    internal async Task<IReadOnlyList<BootstrapDeclarativePlanAction>> InspectAsync(BootstrapAepToolMaterializationRequest request,
        ResourceScopeRef owner, CancellationToken ct)
    {
        var (installation, provider, selected) = await DiscoverAsync(request, owner, ct);
        var providerAddress = new ScopedResourceAddress(owner, provider.Namespace, provider.Kind, provider.Name);
        var toolAddress = new ScopedResourceAddress(owner, provider.Namespace, ToolResourceKinds.Tool,
            ToolManagementService.ToolResourceName(provider.Name, request.ContributionId));
        var approval = new BootstrapAepToolMaterializationApproval(request, installation.Registration, providerAddress, toolAddress,
            selected.MappingDigest, ToolManagementService.ExactAepDescriptorDigest(selected.Descriptor));
        var existingProvider = await tools.GetProviderExactAsync(owner, provider.Name, provider.Namespace, ct);
        var existingTool = await tools.GetToolExactAsync(owner, toolAddress.Name, toolAddress.Namespace, ct);
        if (existingProvider is not null && !MatchesProvider(existingProvider.Value, approval, installation)
            || existingTool is not null && (existingProvider is null || !MatchesTool(existingTool.Value, approval, installation)))
            throw Changed();
        if (request.EnableOnCreate && (selected.RequiresStoreProfile || existingTool is { Value.Definition.Enabled: false }))
            throw new BootstrapApprovedPreflightException("bootstrap_aep_tool_activation_requires_separate_approval");
        return
        [
            Action(providerAddress, existingProvider, [], "aep-tool-required-provider"),
            Action(toolAddress, existingTool, [NativeGraph.Id(providerAddress)],
                request.EnableOnCreate && existingTool is null ? "aep-tool-enable-on-create" : "selected")
        ];

        BootstrapDeclarativePlanAction Action<T>(ScopedResourceAddress address, StoredResource<T>? existing, IReadOnlyList<string> dependencies,
            string reason) where T : Resource => new(NativeGraph.Id(address),
            existing is null ? BootstrapDeclarativeActionKind.Create : BootstrapDeclarativeActionKind.Retain,
            address.Address, owner, null, existing is null ? null : Revision(existing),
            existing?.Value.Governance ?? ToolManagementService.AepToolAuthority(installation), dependencies, [reason])
            { AepToolMaterialization = approval };
    }

    internal async Task<BootstrapDeclarativeEffectReceipt> ExecuteAsync(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, string key, Func<CancellationToken, Task> fence, CancellationToken ct)
    {
        if (action.AepToolMaterialization is not { } approval) throw Changed();
        if (action.Kind == BootstrapDeclarativeActionKind.Retain)
        {
            await fence(ct);
            return await ObserveAsync(execution, action, key, ct) ?? throw Changed();
        }

        var (installation, provider, discovered) = await DiscoverAsync(approval.Request, approval.Registration.ScopeRef, ct);
        if (installation.Registration != approval.Registration || discovered.MappingDigest != approval.MappingDigest
            || ToolManagementService.ExactAepDescriptorDigest(discovered.Descriptor) != approval.DescriptorDigest
            || approval.Request.EnableOnCreate && discovered.RequiresStoreProfile)
            throw Changed();

        var address = action.Resource?.Kind == ToolResourceKinds.ToolProvider ? approval.Provider : approval.Tool;
        if (action.Resource != address.Address || action.Owner != address.ScopeRef || action.Kind != BootstrapDeclarativeActionKind.Create
            || action.ExpectedGovernance != ToolManagementService.AepToolAuthority(installation))
            throw Changed();
        var current = address == approval.Provider ? null : await ProviderPrerequisiteAsync(execution, approval, installation, ct);
        using var nativeAuthority = governance.PushExact(ToolManagementService.AepToolAuthority(installation), address);
        using var provenance = governance.PushBootstrap(new(InstallationProfile(installation), Profile, installation.ExtensionVersion,
            execution.ApplicationId, address.ScopeRef, key),
            (kind, ns, name, _) => kind == address.Kind && ns == address.Namespace && name == address.Name,
            (_, _, _, _, _) => { });
        _ = await ResolveInstallationAsync(approval.Request, address.ScopeRef, ct);
        await fence(ct);
        if (current is null)
            _ = await tools.CreateExactAepProviderAsync(provider, installation, ct);
        else
            _ = await tools.CreateExactAepToolAsync(current.Value, current.ETag, installation, discovered, approval.Request.EnableOnCreate, ct);

        return await ObserveAsync(execution, action, key, ct)
            ?? throw new InvalidOperationException("The exact AEP Tool write returned no native receipt.");
    }

    internal async Task<BootstrapDeclarativeEffectReceipt?> ObserveAsync(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, string key, CancellationToken ct)
    {
        if (action.AepToolMaterialization is not { } approval) return null;
        AepToolDiscoveryInstallation installation;
        var owner = approval.Registration.ScopeRef;
        try { (installation, _) = await ResolveInstallationAsync(approval.Request, owner, ct); }
        catch (BootstrapApprovedPreflightException) { return null; }
        if (installation.Registration != approval.Registration) return null;
        if (action.Resource == approval.Provider.Address)
        {
            var provider = await tools.GetProviderExactAsync(owner, approval.Provider.Name, approval.Provider.Namespace, ct);
            if (provider is null || !MatchesProvider(provider.Value, approval, installation)
                || action.Kind == BootstrapDeclarativeActionKind.Create && provider.Value.Definition.Discovery.LastDiscoveryAt is not null
                || !Verified(provider, execution.ApplicationId, action, installation, key)) return null;
            return new(key, approval.Provider, Revision(provider));
        }
        if (action.Resource != approval.Tool.Address) return null;
        try { _ = await ProviderPrerequisiteAsync(execution, approval, installation, ct); }
        catch (BootstrapApprovedPreflightException) { return null; }
        var tool = await tools.GetToolExactAsync(owner, approval.Tool.Name, approval.Tool.Namespace, ct);
        if (tool is null || !MatchesTool(tool.Value, approval, installation)
            || action.Kind == BootstrapDeclarativeActionKind.Create && tool.Value.Definition.Enabled != approval.Request.EnableOnCreate
            || !Verified(tool, execution.ApplicationId, action, installation, key)) return null;
        return new(key, approval.Tool, Revision(tool));
    }

    private async Task<(AepToolDiscoveryInstallation Installation, ToolProviderResource Provider, ExactAepToolDiscovery Selection)> DiscoverAsync(
        BootstrapAepToolMaterializationRequest request, ResourceScopeRef owner, CancellationToken ct)
    {
        var (installation, registration) = await ResolveInstallationAsync(request, owner, ct);
        var provider = ToolManagementService.AepProvider(registration);
        try
        {
            return (installation, provider, await tools.DiscoverExactAepToolAsync(provider, installation, request.ContributionId, ct));
        }
        catch (Exception exception) when (exception is AepProtocolException or HttpRequestException or ToolResolutionException
            or ToolResourceValidationException or InvalidOperationException or ModelContextProtocol.McpException
            || exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new BootstrapApprovedPreflightException("bootstrap_aep_tool_unavailable", awaitingProvider: true);
        }
    }

    private async Task<(AepToolDiscoveryInstallation Installation, ExtensionRegistrationResource Registration)> ResolveInstallationAsync(
        BootstrapAepToolMaterializationRequest request, ResourceScopeRef owner, CancellationToken ct)
    {
        if (request.Installation is not { InstanceId: var id, ExtensionId.Length: >= 1 and <= 128, ExtensionVersion.Length: >= 1 and <= 128 } pin
            || id == Guid.Empty || !ValidRevision(pin.Registration) || !ValidRevision(pin.Enrollment)
            || request.ContributionId is not { Length: >= 1 and <= 128 } contribution || contribution.Any(char.IsControl)
            || string.IsNullOrWhiteSpace(contribution)) throw Changed();
        var enrollmentAddress = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default,
            ExtensionKinds.AepEnrollmentRequest, id.ToString("N"));
        var enrollment = await store.GetExactAsync<AepEnrollmentRequestResource>(enrollmentAddress, ct);
        if (enrollment is not { Value.Definition: { State: AepEnrollmentState.Available, RegistrationName: { Length: > 0 } name } enrolled }
            || enrollment.Value.ScopeRef != enrollmentAddress.ScopeRef || enrollment.Value.Address != enrollmentAddress.Address
            || enrolled.TargetScopeRef != owner
            || enrolled.InstanceId != id || enrolled.ExtensionId != pin.ExtensionId
            || new BootstrapAepResourceRevision(enrollment.Value.Uid, enrollment.Value.Generation, enrollment.ETag) != pin.Enrollment)
            throw Changed();
        var registrationAddress = new ScopedResourceAddress(owner, ResourceNamespace.Default, ExtensionKinds.ExtensionRegistration, name);
        var registration = await store.GetExactAsync<ExtensionRegistrationResource>(registrationAddress, ct);
        if (registration is not { Value: { Definition.Enabled: true } value } || value.ScopeRef != owner || value.Address != registrationAddress.Address
            || value.Definition.ExpectedExtensionId != pin.ExtensionId || value.Definition.Credential is null
            || value.Definition.AuthenticationMode != AepTransportAuthenticationMode.StaticBearer
            || !BootstrapExtensionReferenceResolver.MatchesInstallation(enrolled, value)
            || new BootstrapAepResourceRevision(value.Uid, value.Generation, registration.ETag) != pin.Registration)
            throw Changed();
        return (new(registrationAddress, value.Uid, value.Generation, registration.ETag, pin.ExtensionId, pin.ExtensionVersion), value);
    }

    private async Task<StoredResource<ToolProviderResource>> ProviderPrerequisiteAsync(BootstrapDeclarativeExecution execution,
        BootstrapAepToolMaterializationApproval approval, AepToolDiscoveryInstallation installation, CancellationToken ct)
    {
        var prerequisite = execution.Steps.SingleOrDefault(step => step.Id == NativeGraph.Id(approval.Provider));
        var stored = await tools.GetProviderExactAsync(approval.Provider.ScopeRef, approval.Provider.Name, approval.Provider.Namespace, ct);
        if (prerequisite is not
            {
                State: BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained,
                Receipt: { Address: { } address, Revision: { } revision }
            }
            || address != approval.Provider || stored is null || Revision(stored) != revision
            || !MatchesProvider(stored.Value, approval, installation))
            throw Changed();
        return stored;
    }

    private static bool MatchesProvider(ToolProviderResource provider, BootstrapAepToolMaterializationApproval approval,
        AepToolDiscoveryInstallation installation) => SameOwner(provider, approval.Provider, installation)
        && provider.Definition is { Enabled: true, ProviderType: ToolProviderType.Aep }
        && provider.Definition.Aep?.Extension == new ResourceReference(approval.Registration.Name, approval.Registration.ScopeRef, approval.Registration.Namespace);

    private static bool MatchesTool(ToolResource tool, BootstrapAepToolMaterializationApproval approval,
        AepToolDiscoveryInstallation installation) => SameOwner(tool, approval.Tool, installation)
        && tool.Definition.Discovery is { Discovered: true, Available: true }
        && tool.Definition.Provider == new ResourceReference(approval.Provider.Name, approval.Provider.ScopeRef, approval.Provider.Namespace)
        && tool.Definition.ExternalId == approval.Request.ContributionId
        && ToolManagementService.ExactAepDescriptorDigest(tool) == approval.DescriptorDigest;

    private static bool SameOwner(Resource resource, ScopedResourceAddress address, AepToolDiscoveryInstallation installation)
    {
        var authority = ToolManagementService.AepToolAuthority(installation);
        return resource.ScopeRef == address.ScopeRef && resource.Address == address.Address
            && resource.Governance.Origin.Kind == authority.Origin.Kind && resource.Governance.Origin.Reference == authority.Origin.Reference
            && resource.Governance.ManagedBy?.Kind == authority.ManagedBy?.Kind && resource.Governance.ManagedBy?.Reference == authority.ManagedBy?.Reference
            && (resource.Governance.AppliedBy is null
            || resource.Governance.AppliedBy is { Profile: Profile, TargetScope: var owner } creation && owner == address.ScopeRef
                && creation.ProfileId == InstallationProfile(installation));
    }

    private static bool Verified<T>(StoredResource<T> stored, Guid applicationId, BootstrapDeclarativePlanAction action,
        AepToolDiscoveryInstallation installation, string key) where T : Resource =>
        stored.Value.Uid != Guid.Empty && stored.Value.Generation >= 1 && !string.IsNullOrWhiteSpace(stored.ETag)
        && (action.Kind == BootstrapDeclarativeActionKind.Retain
            ? Revision(stored) == action.ExpectedRevision && stored.Value.Governance == action.ExpectedGovernance
            : action.Kind == BootstrapDeclarativeActionKind.Create && stored.Value.Generation == 1
                && stored.Value.Governance.AppliedBy is { } applied && applied.ApplicationId == applicationId
                && applied.Location == key && applied.Version == installation.ExtensionVersion
                && (stored.Value.Governance with { AppliedBy = null }) == action.ExpectedGovernance);

    private static string InstallationProfile(AepToolDiscoveryInstallation installation) => $"{Profile}-{installation.RegistrationUid:D}";

    private static BootstrapCompositionDependencyRevision Revision<T>(StoredResource<T> stored) where T : Resource =>
        new(stored.Value.Uid, stored.Value.Generation, stored.ETag, null);

    private static bool ValidRevision(BootstrapAepResourceRevision? revision) =>
        revision is { Uid: var uid, Generation: >= 1 } && uid != Guid.Empty && !string.IsNullOrWhiteSpace(revision.ETag);

    internal static bool ValidPlan(BootstrapAepToolMaterializationRequest request, BootstrapDeclarativePlanTarget target,
        IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, IReadOnlyList<BootstrapDeclarativePlanAction> actions) =>
        profiles.Count == 0 && target.ExistingScope is { } owner
        && target.PlannedWorkspace is null && target.Scope == ProfileScope(owner)
        && actions is [{ AepToolMaterialization: { } approval, DependsOn: [] } provider,
        { AepToolMaterialization: { } toolApproval, DependsOn: [var prerequisite] } tool]
        && approval == toolApproval && approval.Request == request && prerequisite == provider.Id
        && approval.Registration is { ScopeRef: var scope, Kind: ExtensionKinds.ExtensionRegistration } && scope == owner
        && approval.Provider == new ScopedResourceAddress(owner, approval.Registration.Namespace, ToolResourceKinds.ToolProvider, approval.Registration.Name)
        && approval.Tool == new ScopedResourceAddress(owner, approval.Registration.Namespace, ToolResourceKinds.Tool,
            ToolManagementService.ToolResourceName(approval.Registration.Name, request.ContributionId))
        && ToolManagementService.AepToolDigest(approval.DescriptorDigest) && ToolManagementService.AepToolDigest(approval.MappingDigest)
        && ValidAction(provider, approval.Provider) && ValidAction(tool, approval.Tool);

    private static bool ValidAction(BootstrapDeclarativePlanAction action, ScopedResourceAddress target) =>
        action.Owner == target.ScopeRef && action.Resource == target.Address && action.Id == NativeGraph.Id(target)
        && action.Manifest is null && action.ExpectedPack is null && action.ExpectedGovernance is not null
        && (action.Kind == BootstrapDeclarativeActionKind.Create && action.ExpectedRevision is null
            || action.Kind == BootstrapDeclarativeActionKind.Retain && action.ExpectedRevision is not null);

    internal static BootstrapProfileScope ProfileScope(ResourceScopeRef owner) => owner.Kind switch
    {
        ResourceScopeKind.Workspace => BootstrapProfileScope.Workspace,
        ResourceScopeKind.Tenant => BootstrapProfileScope.Tenant,
        _ => BootstrapProfileScope.Instance
    };

    private static BootstrapApprovedPreflightException Changed() => new("bootstrap_aep_tool_selection_changed");
}
