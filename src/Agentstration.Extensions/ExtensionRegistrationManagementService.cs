using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Sources.Contracts;

namespace Agentstration.Extensions;

public sealed class ExtensionRegistrationValidationException(string message) : Exception(message);
public sealed class ExtensionRegistrationNotFoundException(ResourceAddress address) : Exception($"Extension registration '{address}' was not found.");
public sealed record ExtensionRegistrationUsage(string Kind, string Name, string DisplayName, string ContributionId);
public sealed class ExtensionRegistrationInUseException(string name, IReadOnlyList<ExtensionRegistrationUsage> usages)
    : Exception($"The extension registration '{name}' is used by {usages.Count} provider resource(s).")
{
    public IReadOnlyList<ExtensionRegistrationUsage> Usages { get; } = usages;
}

public sealed class ExtensionRegistrationManagementService(
    IResourceStore store,
    IResourceReferenceResolver references,
    ResourceScopeOperationService scopeOperations,
    Agentstration.Aep.Client.AepTransportSecurityOptions? transportOptions = null,
    IRequestContextScopeFactory? requestScopes = null,
    IResourceLifecycleStore? lifecycle = null)
{
    public Task<StoredResource<ExtensionRegistrationResource>?> GetAsync(
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken) =>
        store.GetAsync<ExtensionRegistrationResource>(
            new(ExtensionKinds.ExtensionRegistration, name, @namespace),
            cancellationToken);

    public Task<StoredResource<ExtensionRegistrationResource>?> GetExactAsync(
        ResourceScopeRef scopeRef,
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken) =>
        store.GetExactAsync<ExtensionRegistrationResource>(
            ScopedResourceAddress.Create(scopeRef, @namespace, ExtensionKinds.ExtensionRegistration, name),
            cancellationToken);

    public Task<IReadOnlyList<StoredResource<ExtensionRegistrationResource>>> ListAsync(
        CancellationToken cancellationToken) =>
        store.ListAllAsync<ExtensionRegistrationResource>(ExtensionKinds.ExtensionRegistration, cancellationToken);

    public async Task<IReadOnlyList<StoredResource<ExtensionRegistrationResource>>> ListCataloguedAsync(
        CancellationToken cancellationToken) =>
        await lifecycle.FilterListedAsync(await ListAsync(cancellationToken), cancellationToken);

    public async Task<StoredResource<ExtensionRegistrationResource>> CreateAsync(
        ExtensionRegistrationResource resource,
        CancellationToken cancellationToken)
    {
        ValidateIdentity(resource);
        var scopeRef = resource.ScopeRef ?? DefaultScopeRef(resource.Definition);
        return await scopeOperations.WriteAsync(resource, scopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var definition = await ValidateDefinitionAsync(resource.Namespace, resource.Metadata.Name, resource.Definition, scopeRef, token);
            if (await GetExactAsync(scopeRef, resource.Namespace, resource.Name, token) is not null)
                throw new ResourceConcurrencyException($"Extension registration '{resource.Address}' already exists in scope '{scopeRef}'.");
            return await store.PutExactAsync(scopeRef, resource with
            {
                ScopeRef = scopeRef,
                Generation = 1,
                Definition = definition,
                Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded }
            },
            null,
            true,
            token);
        }, cancellationToken);
    }

    public async Task<StoredResource<ExtensionRegistrationResource>> PutAsync(
        ResourceNamespace @namespace,
        string name,
        ExtensionRegistrationProperties definition,
        string? ifMatch,
        CancellationToken cancellationToken)
    {
        var existing = await GetAsync(@namespace, name, cancellationToken)
            ?? throw new ExtensionRegistrationNotFoundException(new(@namespace, ExtensionKinds.ExtensionRegistration, name));
        if (existing.Value.Definition.Source != ExtensionRegistrationSource.Manual)
            throw new ExtensionRegistrationValidationException("Configuration and Aspire extension registrations are read-only.");
        var scopeRef = existing.Value.ScopeRef ?? throw new ExtensionRegistrationValidationException("The extension registration has no ownership scope.");
        return await scopeOperations.WriteAsync(existing.Value, scopeRef, AuthorizationPermissions.ResourcesWrite, async token =>
        {
            var validated = await ValidateDefinitionAsync(@namespace, name, definition, scopeRef, token);
            var updated = await store.PutExactAsync(scopeRef, existing.Value with
            {
                Generation = checked(existing.Value.Generation + 1),
                Definition = validated,
                Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded }
            },
            ifMatch,
            false,
            token);
            await SynchronizeEnrollmentStateAsync(updated.Value, token);
            return updated;
        }, cancellationToken);
    }

    public async Task DeleteAsync(
        ResourceNamespace @namespace,
        string name,
        string? ifMatch,
        CancellationToken cancellationToken)
    {
        var existing = await GetAsync(@namespace, name, cancellationToken)
            ?? throw new ExtensionRegistrationNotFoundException(new(@namespace, ExtensionKinds.ExtensionRegistration, name));
        if (existing.Value.Definition.Source != ExtensionRegistrationSource.Manual)
            throw new ExtensionRegistrationValidationException("Configuration and Aspire extension registrations are read-only.");
        var scopeRef = existing.Value.ScopeRef ?? throw new ExtensionRegistrationValidationException("The extension registration has no ownership scope.");
        var usages = await GetUsagesAsync(scopeRef, @namespace, name, cancellationToken);
        if (usages.Count > 0) throw new ExtensionRegistrationInUseException(name, usages);
        await scopeOperations.WriteAsync(existing.Value, scopeRef, AuthorizationPermissions.ResourcesDelete, async token =>
        {
            await store.DeleteExactAsync(
                ScopedResourceAddress.Create(scopeRef, @namespace, ExtensionKinds.ExtensionRegistration, name),
                ifMatch,
                token);
            return true;
        }, cancellationToken);
    }

    public async Task<StoredResource<ExtensionRegistrationResource>> SynchronizeAsync(
        string name,
        ExtensionRegistrationProperties definition,
        CancellationToken cancellationToken) =>
        await SynchronizeAsync(name, definition, ResourceScopeRef.Instance, cancellationToken);

    public async Task<StoredResource<ExtensionRegistrationResource>> SynchronizeAsync(
        string name,
        ExtensionRegistrationProperties definition,
        ResourceScopeRef scopeRef,
        CancellationToken cancellationToken)
    {
        if (definition.Source == ExtensionRegistrationSource.Manual)
            throw new ExtensionRegistrationValidationException("Discovered registrations must identify their configuration source.");
        var @namespace = ResourceNamespace.Default;
        var validated = await ValidateDefinitionAsync(@namespace, name, definition, scopeRef, cancellationToken);
        var existing = await GetExactAsync(scopeRef, @namespace, name, cancellationToken);
        if (existing is null)
        {
            try
            {
                return await CreateAsync(new ExtensionRegistrationResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ExtensionKinds.ExtensionRegistration,
                    Metadata = new ResourceMetadata { Name = name },
                    ScopeRef = scopeRef,
                    Definition = validated
                }, cancellationToken);
            }
            catch (ResourceConcurrencyException)
            {
                using var recoveryScope = scopeRef == ResourceScopeRef.Instance
                    ? requestScopes?.PushSystem()
                    : null;
                existing = await GetExactAsync(scopeRef, @namespace, name, cancellationToken);
                if (existing is null) throw;
            }
        }
        if (existing.Value.Definition == validated) return existing;
        return await store.PutExactAsync(scopeRef, existing.Value with
        {
            Generation = checked(existing.Value.Generation + 1),
            Definition = validated,
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded }
        }, existing.ETag, false, cancellationToken);
    }

    public async Task<IReadOnlyList<ExtensionRegistrationUsage>> GetUsagesAsync(
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken)
    {
        var registration = await GetAsync(@namespace, name, cancellationToken)
            ?? throw new ExtensionRegistrationNotFoundException(new(@namespace, ExtensionKinds.ExtensionRegistration, name));
        return await GetUsagesAsync(
            registration.Value.ScopeRef ?? throw new ExtensionRegistrationValidationException("The extension registration has no ownership scope."),
            @namespace,
            name,
            cancellationToken);
    }

    private async Task<IReadOnlyList<ExtensionRegistrationUsage>> GetUsagesAsync(
        ResourceScopeRef scopeRef,
        ResourceNamespace @namespace,
        string name,
        CancellationToken cancellationToken) =>
        [
            .. (await store.ListAllAsync<ModelProviderResource>(ModelResourceKinds.ModelProvider, cancellationToken))
            .Where(value =>
            {
                var address = value.Value.Definition.Extension.Resolve(value.Value.Namespace, ExtensionKinds.ExtensionRegistration);
                return address.Namespace == @namespace && string.Equals(address.Name, name, StringComparison.Ordinal);
            })
            .Select(value => new ExtensionRegistrationUsage(
                value.Value.Kind,
                value.Value.Name,
                value.Value.Definition.DisplayName,
                value.Value.Definition.ContributionId)),
            .. (await store.ListAllAsync<SourceProviderResource>(SourceResourceKinds.SourceProvider, cancellationToken))
            .Where(value =>
            {
                var address = value.Value.Definition.Extension.Resolve(value.Value.Namespace, ExtensionKinds.ExtensionRegistration);
                return address.Namespace == @namespace
                    && string.Equals(address.Name, name, StringComparison.Ordinal)
                    && (value.Value.Definition.Extension.ScopeRef is null
                        || value.Value.Definition.Extension.ScopeRef == scopeRef);
            })
            .Select(value => new ExtensionRegistrationUsage(
                value.Value.Kind,
                value.Value.Name,
                value.Value.Definition.DisplayName,
                value.Value.Definition.ContributionId)),
            .. (await store.ListAllAsync<ConnectedServiceTypeResource>(
                ConnectedServiceResourceKinds.ConnectedServiceType, cancellationToken))
            .Where(value => string.Equals(value.Value.Governance.ManagedBy?.Reference,
                $"{scopeRef.Value}/{ExtensionKinds.ExtensionRegistration}/{@namespace}/{name}",
                StringComparison.Ordinal))
            .Select(value => new ExtensionRegistrationUsage(
                value.Value.Kind,
                value.Value.Name,
                value.Value.Definition.DisplayName,
                value.Value.Definition.PreferredVersion))
        ];

    private async Task<ExtensionRegistrationProperties> ValidateDefinitionAsync(
        ResourceNamespace @namespace,
        string name,
        ExtensionRegistrationProperties definition,
        ResourceScopeRef ownerScopeRef,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.DisplayName))
            throw new ExtensionRegistrationValidationException("A display name is required.");
        if (definition.Endpoint is null || !definition.Endpoint.IsAbsoluteUri || definition.Endpoint.Scheme is not ("http" or "https"))
            throw new ExtensionRegistrationValidationException("Extension endpoint must be an absolute HTTP(S) URL.");
        if (!string.IsNullOrEmpty(definition.Endpoint.UserInfo)
            || !string.IsNullOrEmpty(definition.Endpoint.Query)
            || !string.IsNullOrEmpty(definition.Endpoint.Fragment))
            throw new ExtensionRegistrationValidationException("Extension endpoint cannot contain credentials, a query string, or a fragment.");
        // Hosts embedding the Extensions module without the HTTP client stack may omit a
        // transport policy. The web host always registers one and therefore enforces
        // the production trust boundary at registration time.
        try
        {
            if (transportOptions is not null)
                Agentstration.Aep.Client.AepTransportSecurity.ValidateEndpoint(definition.Endpoint, transportOptions);
        }
        catch (Agentstration.Aep.Client.AepTransportSecurityException exception)
        {
            throw new ExtensionRegistrationValidationException(exception.Message);
        }
        var endpoint = Normalize(definition.Endpoint);
        if (definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile
            && definition.Source == ExtensionRegistrationSource.Manual)
            throw new ExtensionRegistrationValidationException("SharedKeyFile enrollment is reserved for orchestrator-managed configuration or Aspire registrations.");
        if (definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile
            && definition.AuthenticationMode != AepTransportAuthenticationMode.StaticBearer)
            throw new ExtensionRegistrationValidationException("SharedKeyFile enrollment requires staticBearer transport authentication.");
        if (definition.AuthenticationMode == AepTransportAuthenticationMode.None && definition.Credential is not null)
            throw new ExtensionRegistrationValidationException("An AEP credential requires the staticBearer authentication mode.");
        if (definition.AuthenticationMode == AepTransportAuthenticationMode.StaticBearer && definition.Credential is null)
            throw new ExtensionRegistrationValidationException("The staticBearer authentication mode requires a Secret credential.");
        if (definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile
            && definition.Source == ExtensionRegistrationSource.Manual)
            throw new ExtensionRegistrationValidationException("SharedKeyFile enrollment is reserved for configuration and Aspire registrations.");
        if (definition.EnrollmentMode == AepEnrollmentMode.SharedKeyFile
            && definition.AuthenticationMode != AepTransportAuthenticationMode.StaticBearer)
            throw new ExtensionRegistrationValidationException("SharedKeyFile enrollment requires staticBearer transport authentication.");
        await ValidateCredentialAsync(@namespace, definition.Credential, ownerScopeRef, cancellationToken);
        var duplicate = (await store.ListVisibleAsync<ExtensionRegistrationResource>(
                ownerScopeRef, ExtensionKinds.ExtensionRegistration, 0, 200, cancellationToken)).FirstOrDefault(value =>
            value.Value.Namespace == @namespace
            && !string.Equals(value.Value.Name, name, StringComparison.Ordinal)
            && Uri.Compare(
                value.Value.Definition.Endpoint,
                endpoint,
                UriComponents.HttpRequestUrl,
                UriFormat.SafeUnescaped,
                StringComparison.OrdinalIgnoreCase) == 0);
        if (duplicate is not null)
            throw new ExtensionRegistrationValidationException(
                $"Endpoint '{endpoint}' is already registered as '{duplicate.Value.Address}'.");
        return definition with
        {
            DisplayName = definition.DisplayName.Trim(),
            Endpoint = endpoint,
            ExpectedExtensionId = string.IsNullOrWhiteSpace(definition.ExpectedExtensionId) ? null : definition.ExpectedExtensionId.Trim()
        };
    }

    private async Task ValidateCredentialAsync(
        ResourceNamespace ownerNamespace,
        ResourceReference? credential,
        ResourceScopeRef ownerScopeRef,
        CancellationToken cancellationToken)
    {
        if (credential is null) return;
        var address = credential.Resolve(ownerNamespace, SecretResourceKinds.Secret);
        if (await references.ResolveAsync<SecretResource>(
                credential, ownerNamespace, SecretResourceKinds.Secret, ownerScopeRef, cancellationToken) is null)
            throw new ExtensionRegistrationValidationException($"Referenced secret '{address}' does not exist or is not visible from '{ownerScopeRef}'.");
    }

    private async Task SynchronizeEnrollmentStateAsync(ExtensionRegistrationResource registration, CancellationToken cancellationToken)
    {
        if (registration.Definition.EnrollmentMode != AepEnrollmentMode.PairingCode
            || registration.ScopeRef is not { } scope)
            return;
        var enrollment = (await store.ListExactAsync<AepEnrollmentRequestResource>(
            ResourceScopeRef.Instance, ExtensionKinds.AepEnrollmentRequest, 0, 200, cancellationToken))
            .FirstOrDefault(value => value.Value.Definition.TargetScopeRef == scope
                && string.Equals(value.Value.Definition.RegistrationName, registration.Name, StringComparison.Ordinal));
        if (enrollment is null || enrollment.Value.Definition.State is not (AepEnrollmentState.Available or AepEnrollmentState.Disabled)) return;
        var state = registration.Definition.Enabled ? AepEnrollmentState.Available : AepEnrollmentState.Disabled;
        if (enrollment.Value.Definition.State == state) return;
        _ = await store.PutExactAsync(ResourceScopeRef.Instance, enrollment.Value with
        {
            Generation = checked(enrollment.Value.Generation + 1),
            Definition = enrollment.Value.Definition with { State = state, Outcome = state == AepEnrollmentState.Disabled ? "registration_disabled" : "available" }
        }, enrollment.ETag, false, cancellationToken);
    }

    private ResourceScopeRef DefaultScopeRef(ExtensionRegistrationProperties definition) =>
        definition.EnrollmentMode == AepEnrollmentMode.PairingCode
            ? scopeOperations.TargetScopeRef(ResourceScopeKind.Workspace)
            : definition.Source == ExtensionRegistrationSource.Manual
                ? scopeOperations.TargetScopeRef(ResourceScopeKind.Tenant)
                : ResourceScopeRef.Instance;

    private static void ValidateIdentity(ExtensionRegistrationResource resource)
    {
        if (resource.Kind != ExtensionKinds.ExtensionRegistration)
            throw new ExtensionRegistrationValidationException($"Kind must be '{ExtensionKinds.ExtensionRegistration}'.");
        if (resource.ApiVersion != ResourceApiVersions.CoreV1)
            throw new ExtensionRegistrationValidationException($"ApiVersion must be '{ResourceApiVersions.CoreV1}'.");
        ArgumentException.ThrowIfNullOrWhiteSpace(resource.Metadata.Name);
    }

    private static Uri Normalize(Uri endpoint) =>
        new(endpoint.AbsoluteUri.TrimEnd('/') + '/', UriKind.Absolute);
}
