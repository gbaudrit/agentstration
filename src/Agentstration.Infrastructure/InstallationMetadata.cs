using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure;

/// <summary>Persists the installation namespace independently of startup leases and administrative scopes.</summary>
public sealed class InstallationMetadata(IResourceStore resources, IRequestContextScopeFactory scopes, IResourceGovernanceContext governance)
    : IInstallationIdentity
{
    private const string Kind = "InstallationMetadata";
    private static readonly ScopedResourceAddress Address = new(ResourceScopeRef.Instance, ResourceNamespace.Default, Kind, "installation");

    public async Task<InstallationUid> ReadAsync(CancellationToken cancellationToken)
    {
        using var system = scopes.PushSystem();
        return Verify(await resources.GetExactAsync<MetadataRecord>(Address, cancellationToken));
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        using var system = scopes.PushSystem();
        var existing = await resources.GetExactAsync<MetadataRecord>(Address, cancellationToken);
        if (existing is not null)
        {
            _ = Verify(existing);
            return;
        }

        var inventory = await resources.ListExactInventoryAsync(ResourceScopeRef.Instance, 0, 1, cancellationToken);
        if (inventory.Count != 0)
        {
            _ = Verify(await resources.GetExactAsync<MetadataRecord>(Address, cancellationToken));
            return;
        }

        using var authority = governance.Push(ResourceGovernance.Core("installation.metadata", "1.0.0"));
        try
        {
            _ = await resources.CreateImmutableAsync(new MetadataRecord
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = Kind,
                ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = Address.Name },
                Generation = 1,
                InstallationUid = Guid.NewGuid()
            }, cancellationToken);
        }
        catch (ResourceConcurrencyException)
        {
            _ = Verify(await resources.GetExactAsync<MetadataRecord>(Address, cancellationToken));
        }
    }

    private static InstallationUid Verify(StoredResource<MetadataRecord>? record)
    {
        if (record?.Value is not { InstallationUid: var uid, Generation: 1 } metadata || uid == Guid.Empty
            || metadata.ScopeRef != ResourceScopeRef.Instance
            || metadata.Governance.ManagedBy is not { Kind: ResourceManagementAuthorityKind.Core, Reference: "installation.metadata" })
            throw new InvalidOperationException("The persistent installation identity is missing or invalid.");
        return new(uid);
    }

    private sealed record MetadataRecord : Resource, IImmutableResource
    {
        public Guid InstallationUid { get; init; }
    }
}
