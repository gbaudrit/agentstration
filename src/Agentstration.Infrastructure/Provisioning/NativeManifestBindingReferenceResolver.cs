using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed class NativeManifestBindingReferenceResolver(ParameterManagementService parameters,
    SecretManagementService secrets) : IResourceManifestBindingReferenceResolver
{
    public async Task<ResourceIdentitySnapshot?> ResolveAsync(ScopedResourceAddress consumer,
        ResourceManifestBindingReference reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (reference.Version is not null || reference.ScopeRef == default || consumer.ScopeRef == default)
            return null;

        var address = reference.Address.Address;
        try
        {
            return reference.Kind switch
            {
                ParameterResourceKinds.Parameter => await parameters.ResolveUseIdentityAsync(
                    new(address, reference.ScopeRef), new(consumer.ScopeRef, consumer.Address), cancellationToken),
                SecretResourceKinds.Secret => await secrets.ResolveUseIdentityAsync(
                    new(address, reference.ScopeRef), new(consumer.ScopeRef, consumer.Address), cancellationToken),
                _ => null
            };
        }
        catch (Exception exception) when (exception is ParameterAccessDeniedException or SecretAccessDeniedException
            or ResourceScopeAccessDeniedException or VaultResourceNotFoundException or SecretVaultUnavailableException)
        {
            return null;
        }
    }
}
