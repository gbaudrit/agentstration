using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Storage;

public sealed class AepStorageTypeProvisioner(StorageTypeManagementService types,
    IResourceGovernanceContext governance) : IAepEnrollmentResourceProvisioner
{
    public async Task ProvisionAsync(ExtensionRegistrationResource registration, AepManifest? authenticatedManifest,
        CancellationToken cancellationToken)
    {
        if (authenticatedManifest?.Contributions.StorageTypes is not { Count: > 0 } contributions
            || authenticatedManifest.Capabilities.ContainsKey(AepDeclarativeCatalogueProtocol.StorageTypesCapability)) return;
        if (!AepStorageTypeDescriptors.IsValid(authenticatedManifest))
            throw new StorageException("storage_contribution_invalid", "The authenticated Storage contribution is invalid.");
        var scope = registration.ScopeRef ?? throw new StorageException("storage_scope_required", "An exact provider scope is required.");
        var provider = new ScopedResourceAddress(scope, registration.Namespace, registration.Kind, registration.Name);
        using var authority = governance.Push(ResourceGovernance.Extension(
            $"{scope.Value}/{registration.Kind}/{registration.Namespace}/{registration.Name}",
            authenticatedManifest.Extension.Id, authenticatedManifest.Extension.Version));
        foreach (var contribution in contributions)
        {
            var ns = ResourceNamespace.Parse(authenticatedManifest.Extension.Id);
            var existing = await types.GetExactAsync(scope, ns, contribution.Id, cancellationToken);
            var published = existing?.Value.Definition.Versions.ToDictionary(item => item.Version, StringComparer.Ordinal);
            _ = await types.SynchronizeManagedAsync(new StorageTypeResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = StorageResourceKinds.StorageType,
                ScopeRef = scope,
                Metadata = new() { Name = contribution.Id, Namespace = ns },
                Definition = new()
                {
                    DisplayName = contribution.DisplayName,
                    Description = contribution.Description,
                    Enabled = existing?.Value.Definition.Enabled ?? true,
                    UsePolicy = existing?.Value.Definition.UsePolicy ?? new(),
                    PreferredVersion = contribution.PreferredVersion,
                    Versions = contribution.Versions.Select(version => AepStorageTypeDescriptors.Map(version, provider,
                        registration.Uid, registration.Generation, contribution.Id,
                        published?.GetValueOrDefault(version.Version)?.Contribution)).ToArray()
                }
            }, cancellationToken);
        }
    }
}
