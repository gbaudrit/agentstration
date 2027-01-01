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

    internal async Task<T> ReconcileVariantAsync<T>(BootstrapPackProfilePin pin, BootstrapProfileRevisionEvidence profile,
        Guid applicationId, ScopedResourceAddress declaration, ScopedResourceAddress target, ResourceGovernance? current,
        string? variant, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        if (declaration.ScopeRef != target.ScopeRef || declaration.Namespace != target.Namespace || declaration.Kind != target.Kind
            || declaration != target && target.Kind != "ModelProfile" || RequiresFamilyReceipt(target.Kind))
            throw Invalid();
        var loaded = await reader.ReadAsync(pin, target.ScopeRef, 32 * 1024 * 1024, cancellationToken);
        if (loaded.Summary.Scope != BootstrapProfileScope.Workspace || loaded.Summary.Name != profile.Profile
            || loaded.Summary.Version != profile.Version)
            throw Invalid();
        loaded = BootstrapVariantSelection.Select([loaded], variant, out _).Single();
        var source = loaded.Resources.SingleOrDefault(value => value.Resource.Metadata.Namespace == declaration.Namespace
            && value.Resource.Kind == declaration.Kind && value.Resource.Metadata.Name == declaration.Name) ?? throw Invalid();
        var provenance = new ResourceBootstrapApplication(BootstrapVersionHistory.DeclarativeProfileId(profile), profile.Profile,
            profile.Version, applicationId, declaration.ScopeRef, source.Location);
        return await deployments.ReconcileVerifiedProfileResourceAsync(pin.Selection.Archive, provenance, target, current, variant, action, cancellationToken);
    }

    internal static bool RequiresFamilyReceipt(string kind) => kind is "ConnectedServiceOperationDiscovery" or "DataSourceQueryExposure" or "StoreProducerBinding";

    private static DeclarativeBootstrapException Invalid() => new("The approved effect does not match the exact verified Pack profile resource and Workspace.");
}
