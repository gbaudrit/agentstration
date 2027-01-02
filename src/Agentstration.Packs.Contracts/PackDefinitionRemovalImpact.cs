using Agentstration.ResourceManagement;

namespace Agentstration.Packs.Contracts;

public sealed record PackDefinitionRemovalImpact(bool NativeProofComplete, bool InUse,
    IReadOnlyList<ResourceIdentitySnapshot> Consumers);

public interface IPackDefinitionRemovalImpactStore
{
    Task<PackDefinitionRemovalImpact> ReadDefinitionRemovalImpactAsync(ResourceIdentitySnapshot target,
        CancellationToken cancellationToken);
}
