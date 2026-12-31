using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed class NativeManifestBindingReferenceResolver(ParameterManagementService parameters,
    SecretManagementService secrets, ConnectedServiceManagementService? services = null) : IResourceManifestBindingReferenceResolver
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
                ConnectedServiceResourceKinds.ConnectedService when consumer.Kind == StorageResourceKinds.Storage && services is not null =>
                    await ResolveServiceAsync(services, consumer, reference, cancellationToken),
                _ => null
            };
        }
        catch (Exception exception) when (exception is ParameterAccessDeniedException or SecretAccessDeniedException
            or ResourceScopeAccessDeniedException or VaultResourceNotFoundException or SecretVaultUnavailableException
            or ConnectedServiceAccessDeniedException or ConnectedServiceValidationException or ConnectedServiceUnavailableException
            or ConnectedServiceTypeRevisionException)
        {
            return null;
        }
    }

    private static async Task<ResourceIdentitySnapshot?> ResolveServiceAsync(ConnectedServiceManagementService services,
        ScopedResourceAddress consumer, ResourceManifestBindingReference reference, CancellationToken cancellationToken)
    {
        var service = await services.AuthorizeAsync(new(reference.Address.Address, reference.ScopeRef),
            new(consumer.ScopeRef, consumer.Address), cancellationToken);
        return service is { ETag: { } eTag } ? new(service.Uid, reference.ScopeRef, service.Namespace, service.Kind, service.Name,
            service.Generation, Version: null, eTag) : null;
    }
}
