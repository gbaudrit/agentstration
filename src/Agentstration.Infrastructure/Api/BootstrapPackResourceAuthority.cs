using Agentstration.Packs;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed class BootstrapPackResourceAuthority
{
    private readonly BootstrapPackCompositionReader reader;
    private readonly PackDeploymentService deployments;

    internal BootstrapPackResourceAuthority(BootstrapPackCompositionReader reader, PackDeploymentService deployments)
    {
        this.reader = reader;
        this.deployments = deployments;
    }

    internal async Task<T> ReconcileAsync<T>(BootstrapPackProfilePin pin, ResourceBootstrapApplication application,
        ScopedResourceAddress target, ResourceGovernance? currentGovernance, string? approvedVariant,
        Func<BootstrapResourceSource, CancellationToken, Task<T>> apply,
        CancellationToken cancellationToken)
    {
        if (RequiresFamilyReceipt(target.Kind))
            throw new DeclarativeBootstrapException("This Pack command requires an exact receipt from its native resource family.");
        var resource = await ReadVerifiedClaimAsync(pin, application, target, cancellationToken, approvedVariant);
        return await deployments.ReconcileVerifiedProfileResourceAsync(pin.Selection.Archive, application, target, currentGovernance, approvedVariant,
            token => apply(resource, token), cancellationToken);
    }

    internal async Task<BootstrapResourceSource> ReadVerifiedClaimAsync(BootstrapPackProfilePin pin,
        ResourceBootstrapApplication application, ScopedResourceAddress target, CancellationToken cancellationToken, string? approvedVariant = null)
    {
        if (target.ScopeRef.Kind != ResourceScopeKind.Workspace || application.TargetScope != target.ScopeRef)
            throw Invalid();
        var loaded = await reader.ReadAsync(pin, target.ScopeRef, 32 * 1024 * 1024, cancellationToken);
        if (loaded.Summary.Scope != BootstrapProfileScope.Workspace || loaded.Summary.Name != application.Profile
            || loaded.Summary.Version != application.Version)
            throw Invalid();
        if (loaded.Summary.Infrastructure is not null)
            loaded = BootstrapVariantSelection.Select([loaded], approvedVariant, out _).Single();
        return loaded.Resources.SingleOrDefault(value => value.Resource.Metadata.Namespace == target.Namespace
            && value.Resource.Kind == target.Kind && value.Resource.Metadata.Name == target.Name && value.Location == application.Location)
            ?? throw Invalid();
    }

    internal static bool RequiresFamilyReceipt(string kind) => kind is "ConnectedServiceOperationDiscovery" or "DataSourceQueryExposure" or "StoreProducerBinding";

    private static DeclarativeBootstrapException Invalid() => new("The approved effect does not match the exact verified Pack profile resource and Workspace.");
}
