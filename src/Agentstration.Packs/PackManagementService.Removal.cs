using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Packs;

public sealed partial class PackManagementService
{
    public Task UninstallAsync(PackIdentity identity, CancellationToken cancellationToken) =>
        UninstallAsync(identity, new PackRemovalOptions(), cancellationToken);

    public Task UninstallAsync(PackIdentity identity, PackRemovalOptions removalOptions, CancellationToken cancellationToken) =>
        UninstallAsync(identity, removalOptions, null, cancellationToken);

    public async Task UninstallAsync(PackIdentity identity, PackRemovalOptions removalOptions, string? expectedETag,
        CancellationToken cancellationToken)
    {
        var installed = await GetAsync(identity, cancellationToken) ?? throw new PackNotFoundException(identity);
        if (expectedETag is not null && !string.Equals(expectedETag, installed.ETag, StringComparison.Ordinal))
            throw new ResourceConcurrencyException("The supplied ETag does not match the installed Pack.");
        if (scopeOperations is not null && installed.Value.ScopeRef is { } scopeRef)
        {
            _ = await scopeOperations.WriteAsync(
                installed.Value,
                scopeRef,
                AuthorizationPermissions.ResourcesDelete,
                async token =>
                {
                    await UninstallCoreAsync(identity, installed, removalOptions, token);
                    return true;
                },
                cancellationToken);
            return;
        }
        await UninstallCoreAsync(identity, installed, removalOptions, cancellationToken);
    }

    private async Task UninstallCoreAsync(
        PackIdentity identity,
        StoredResource<InstalledPackResource> installed,
        PackRemovalOptions removalOptions,
        CancellationToken cancellationToken)
    {
        foreach (var resource in installed.Value.Definition.ManagedResources)
        {
            if (!handlers.TryGetValue(resource.Kind, out var handler))
                throw new PackValidationException("pack_resource_kind_unsupported", $"Resource kind '{resource.Kind}' has no installed handler.");
            var token = await handler.GetVersionTokenAsync(resource.Namespace, resource.Name, cancellationToken);
            if (token is null) continue;
            if (!string.Equals(token, resource.VersionToken, StringComparison.Ordinal))
            {
                var error = new PackResourceModifiedException(resource.Kind, resource.Name);
                await RecordUninstallFailureAsync(installed, installed.Value.Definition.ManagedResources, error);
                throw error;
            }
            await handler.ValidateRemovalAsync(resource, removalOptions, cancellationToken);
        }

        installed = await UpdateAsync(installed, installed.Value.Definition with { State = InstalledPackState.Uninstalling }, ProvisioningState.Deleting, cancellationToken);
        var remaining = installed.Value.Definition.ManagedResources.ToList();
        try
        {
            foreach (var resource in installed.Value.Definition.ManagedResources.Reverse())
            {
                if (!handlers.TryGetValue(resource.Kind, out var handler))
                    throw new PackValidationException("pack_resource_kind_unsupported", $"Resource kind '{resource.Kind}' has no installed handler.");
                var currentToken = await handler.GetVersionTokenAsync(resource.Namespace, resource.Name, cancellationToken);
                if (currentToken is not null)
                {
                    if (!string.Equals(currentToken, resource.VersionToken, StringComparison.Ordinal))
                        throw new PackResourceModifiedException(resource.Kind, resource.Name);
                    using var reconciliation = BeginManagedResourceReconciliation(identity, installed.Value.ScopeRef, installed.Value.Definition.Version);
                    await handler.DeleteAsync(resource, removalOptions, cancellationToken);
                }
                remaining.Remove(resource);
                installed = await UpdateAsync(installed, installed.Value.Definition with { ManagedResources = remaining.ToArray() }, ProvisioningState.Deleting, cancellationToken);
            }

            if (installed.Value.ScopeRef is { } scopeRef)
                await store.DeleteExactAsync(ScopedResourceAddress.Create(scopeRef, installed.Value.Namespace, PackKinds.InstalledPack, identity.ResourceName), installed.ETag, cancellationToken);
            else
                await store.DeleteAsync(new(PackKinds.InstalledPack, identity.ResourceName), installed.ETag, cancellationToken);
        }
        catch (Exception exception)
        {
            await RecordUninstallFailureAsync(installed, remaining.ToArray(), exception);
            throw;
        }
    }

    private async Task RecordUninstallFailureAsync(StoredResource<InstalledPackResource> installed,
        IReadOnlyList<ManagedPackResource> remaining, Exception error)
    {
        _ = await UpdateAsync(installed, installed.Value.Definition with
        {
            State = InstalledPackState.Degraded,
            ManagedResources = remaining,
            ErrorCode = "pack_uninstallation_failed",
            ErrorMessage = error.Message
        }, ProvisioningState.Failed, CancellationToken.None);
    }
}
