using System.Text.Json;
using Agentstration.Aep.Client;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Bootstrap;

/// <summary>Proves the issuing installation for native type declarations selected from an AEP catalogue.</summary>
public sealed class BootstrapAepManagedTypes(AepDeclarativeCatalogueReader catalogues, IResourceStore store,
    BootstrapConnectedServiceTypeReferences? typeReferences = null)
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    internal async Task<bool> CanPlanAsync(BootstrapCompositionRootEvidence publication, string? currentETag,
        CancellationToken cancellationToken)
    {
        if (!IsManagedType(publication) || publication.Catalog is not { } unit) return false;
        if (unit.ProvisionalAep is { } stage)
            return currentETag is null && stage.Installation.TargetScope == publication.Target.ScopeRef;
        if (unit.Aep is not { } pin) return false;
        var target = publication.Target;
        try
        {
            var definition = await ReadVerifiedDefinitionAsync(publication, pin, cancellationToken);
            var (prepared, authority, registrationUid) = await PrepareAsync(publication, definition, cancellationToken);
            if (currentETag is null) return true;
            if (typeReferences is not null)
                prepared = await typeReferences.BindAsync(target.Kind, prepared, target.ScopeRef, cancellationToken);
            return target.Kind switch
            {
                StorageResourceKinds.StorageType => await MatchesStorageAsync(target, prepared, authority, registrationUid, currentETag, cancellationToken),
                ConnectedServiceResourceKinds.ConnectedServiceOperationType => await MatchesConnectedServiceAsync<ConnectedServiceOperationTypeResource, ConnectedServiceOperationTypeProperties, ConnectedServiceOperationTypeVersionDescriptor>(
                    target, prepared, authority, currentETag, value => value.Definition.Enabled ? value.Definition : null,
                    value => value.Versions, cancellationToken),
                _ => await MatchesConnectedServiceAsync<ConnectedServiceTypeResource, ConnectedServiceTypeProperties, ConnectedServiceTypeVersionDescriptor>(
                    target, prepared, authority, currentETag, value => value.Definition.Enabled ? value.Definition : null,
                    value => value.Versions, cancellationToken)
            };
        }
        catch (Exception exception) when (exception is AepProtocolException or BootstrapDependencyException
            or BootstrapApprovedPreflightException or ResourceValidationException or JsonException)
        {
            return false;
        }
    }

    internal async Task<(BootstrapCompositionDependencyRevision Revision, ResourceGovernance Governance, ResourceGovernance Authority)> VerifyReplacementTypeAsync(
        BootstrapCompositionRootEvidence publication, CancellationToken cancellationToken)
    {
        if (!IsManagedType(publication) || publication.Catalog?.Aep is not { } pin) throw MissingAuthority();
        try
        {
            var definition = await ReadVerifiedDefinitionAsync(publication, pin, cancellationToken);
            var (prepared, authority, _) = await PrepareAsync(publication, definition, cancellationToken);
            var target = publication.Target;
            return target.Kind == StorageResourceKinds.StorageType
                ? await VerifyExactAsync<StorageTypeResource, StorageTypeProperties>(target, prepared, authority,
                    resource => resource.Definition.Enabled ? resource.Definition : null, cancellationToken)
                : await VerifyExactAsync<ConnectedServiceTypeResource, ConnectedServiceTypeProperties>(target, prepared, authority,
                    resource => resource.Definition.Enabled ? resource.Definition : null, cancellationToken);
        }
        catch (Exception exception) when (exception is AepProtocolException or BootstrapDependencyException or ResourceValidationException or JsonException)
        { throw new BootstrapApprovedPreflightException("bootstrap_plan_managed_authority_required", exception); }
    }

    private async Task<(BootstrapCompositionDependencyRevision Revision, ResourceGovernance Governance, ResourceGovernance Authority)> VerifyExactAsync<TResource, TDefinition>(
        ScopedResourceAddress target, JsonElement prepared, ResourceGovernance authority,
        Func<TResource, TDefinition?> readEnabledDefinition, CancellationToken cancellationToken)
        where TResource : Resource where TDefinition : class
    {
        var expected = ResourceManifestSerializer.FromJsonStrict<TDefinition>(prepared.GetRawText());
        var actual = await store.GetExactAsync<TResource>(target, cancellationToken);
        if (actual is null || readEnabledDefinition(actual.Value) is not { } definition || (actual.Value.Governance with { AppliedBy = null }) != authority
            || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(definition, Json), JsonSerializer.SerializeToElement(expected, Json)))
            throw MissingAuthority();
        return (new(actual.Value.Uid, actual.Value.Generation, actual.ETag, null), actual.Value.Governance, authority);
    }

    private async Task<JsonElement> ReadVerifiedDefinitionAsync(BootstrapCompositionRootEvidence publication, BootstrapAepCataloguePin pin,
        CancellationToken cancellationToken)
    {
        var unit = publication.Catalog!;
        var selection = BootstrapAepCompositionReader.Select(pin, publication.Target.ScopeRef);
        var source = await catalogues.OpenManifestCatalogue(selection).GetAsync(unit.Reference, unit.IndexDigest, cancellationToken);
        if (source.Entry.ManagementIntent != ResourceManifestManagementIntent.ExtensionManaged || source.Entry.ContentDigest != unit.ContentDigest
            || source.Entry.CanonicalDigest != unit.CanonicalDigest || source.BindingUses.Count != 0)
            throw MissingAuthority();
        return source.Manifest.GetProperty("definition");
    }

    internal async Task<(JsonElement Definition, ResourceGovernance Authority, Guid RegistrationUid)> PrepareAsync(
        BootstrapCompositionRootEvidence publication, JsonElement definition, CancellationToken cancellationToken)
    {
        if (!IsManagedType(publication) || publication.Catalog?.Aep is not { } pin) throw MissingAuthority();
        var target = publication.Target;
        var storage = target.Kind == StorageResourceKinds.StorageType;
        var (registration, runtime) = await catalogues.ReadManagementAuthorityAsync(
            BootstrapAepCompositionReader.Select(pin, target.ScopeRef), storage, cancellationToken);
        var authority = ResourceGovernance.Extension(BootstrapExtensionReferenceResolver.InstallationReference(registration),
            pin.Installation.ExtensionId, pin.Installation.ExtensionVersion);
        if (!storage) return (definition, authority, registration.Uid);

        if (runtime is null || !AepStorageTypeDescriptors.IsValid(runtime)
            || runtime.Contributions.StorageTypes?.SingleOrDefault(item => item.Id == target.Name) is not { } contribution)
            throw MissingAuthority();
        var declared = ResourceManifestSerializer.FromJsonStrict<StorageTypeProperties>(definition.GetRawText());
        var provider = new ScopedResourceAddress(target.ScopeRef, registration.Namespace, registration.Kind, registration.Name);
        var versions = contribution.Versions.ToDictionary(version => version.Version, version =>
            AepStorageTypeDescriptors.Map(version, provider, registration.Uid, registration.Generation, contribution.Id), StringComparer.Ordinal);
        var attested = new List<StorageTypeVersionDescriptor>(declared.Versions.Count);
        foreach (var requested in declared.Versions)
        {
            if (requested.Contribution is not null || !versions.TryGetValue(requested.Version, out var version)
                || StorageDigests.Version(requested) != StorageDigests.Version(version with { Contribution = null }))
                throw MissingAuthority();
            attested.Add(version);
        }
        return (JsonSerializer.SerializeToElement(declared with { Versions = attested }, Json), authority, registration.Uid);
    }

    private async Task<bool> MatchesConnectedServiceAsync<TResource, TDefinition, TVersion>(ScopedResourceAddress address, JsonElement definition,
        ResourceGovernance authority, string etag, Func<TResource, TDefinition?> readEnabledDefinition,
        Func<TDefinition, IReadOnlyList<TVersion>> versions, CancellationToken cancellationToken)
        where TResource : Resource where TDefinition : class
    {
        var expected = versions(ResourceManifestSerializer.FromJsonStrict<TDefinition>(definition.GetRawText()));
        var actual = await store.GetExactAsync<TResource>(address, cancellationToken);
        return actual is not null && actual.ETag == etag && SameOwner(actual.Value.Governance, authority)
            && readEnabledDefinition(actual.Value) is { } enabled
            && expected.All(version => versions(enabled).Any(candidate => JsonElement.DeepEquals(
                JsonSerializer.SerializeToElement(version, Json), JsonSerializer.SerializeToElement(candidate, Json))));
    }

    private async Task<bool> MatchesStorageAsync(ScopedResourceAddress address, JsonElement definition,
        ResourceGovernance authority, Guid registrationUid, string etag, CancellationToken cancellationToken)
    {
        var expected = ResourceManifestSerializer.FromJsonStrict<StorageTypeProperties>(definition.GetRawText());
        var actual = await store.GetExactAsync<StorageTypeResource>(address, cancellationToken);
        return actual is { Value.Definition.Enabled: true } && actual.ETag == etag && SameOwner(actual.Value.Governance, authority)
            && expected.Versions.All(version => actual.Value.Definition.Versions.Any(candidate => candidate.Version == version.Version
                && candidate.Contribution is { } attestation && attestation.ProviderUid == registrationUid
                && attestation.Digest == version.Contribution?.Digest
                && StorageDigests.Version(candidate with { Contribution = null }) == StorageDigests.Version(version with { Contribution = null })));
    }

    private static bool SameOwner(ResourceGovernance value, ResourceGovernance authority) =>
        value.Origin.Kind == authority.Origin.Kind && value.Origin.Reference == authority.Origin.Reference
        && value.ManagedBy?.Kind == authority.ManagedBy?.Kind && value.ManagedBy?.Reference == authority.ManagedBy?.Reference;

    private static bool IsManagedType(BootstrapCompositionRootEvidence publication) =>
        publication is { ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged, Catalog: { } unit }
        && (SupportsReplacementKind(publication.Target.Kind) || publication.Target.Kind == ConnectedServiceResourceKinds.ConnectedServiceOperationType)
        && (unit.Aep?.Installation.ExtensionId ?? unit.ProvisionalAep?.Installation.ExtensionId) is { } extensionId
        && string.Equals(extensionId, publication.Target.Namespace.Value, StringComparison.OrdinalIgnoreCase)
        && unit.Reference.Catalog.Provider == $"aep.{extensionId}"
        && unit.Reference.Manifest.Namespace == publication.Target.Namespace
        && unit.Reference.Manifest.Kind == publication.Target.Kind && unit.Reference.Manifest.Name == publication.Target.Name;

    internal static bool SupportsReplacementKind(string kind) => kind is ConnectedServiceResourceKinds.ConnectedServiceType or StorageResourceKinds.StorageType;

    private static BootstrapApprovedPreflightException MissingAuthority() => new("bootstrap_plan_managed_authority_required");
}
