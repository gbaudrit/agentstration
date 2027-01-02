using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Tools;

public sealed partial class ToolManagementService
{
    private const int MaximumSelectedDescriptorBytes = 256 * 1024;

    internal static ToolProviderResource AepProvider(ExtensionRegistrationResource registration)
    {
        var scope = registration.ScopeRef ?? throw new ToolResourceValidationException("The Extension Registration has no ownership scope.");
        return new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.ToolProvider,
            Metadata = new ResourceMetadata { Name = registration.Name, Namespace = registration.Namespace },
            ScopeRef = scope,
            Generation = 1,
            Definition = new ToolProviderProperties
            {
                DisplayName = registration.Definition.DisplayName,
                ProviderType = ToolProviderType.Aep,
                Aep = new AepToolProviderConfiguration { Extension = new(registration.Name, scope, registration.Namespace) }
            }
        };
    }

    internal async Task<ExactAepToolDiscovery> DiscoverExactAepToolAsync(ToolProviderResource provider, AepToolDiscoveryInstallation installation,
        string contributionId, CancellationToken cancellationToken)
    {
        ValidateProvider(provider);
        if (provider.Definition.ProviderType != ToolProviderType.Aep || DiscoveryFor(provider) is not IExactAepToolDiscovery discovery)
            throw new ToolResourceValidationException("Exact AEP Tool discovery is unavailable.");
        var selected = await discovery.DiscoverToolAsync(provider, installation, contributionId, cancellationToken);
        if (selected.Descriptor.ExternalId != contributionId || string.IsNullOrWhiteSpace(selected.Descriptor.DisplayName)
            || selected.Descriptor.InputSchema.ValueKind != JsonValueKind.Object
            || selected.Descriptor.OutputSchema is { ValueKind: not JsonValueKind.Object }
            || !AepToolDigest(selected.MappingDigest) || ToolDescriptorBytes(selected.Descriptor).Length > MaximumSelectedDescriptorBytes)
            throw new ToolResourceValidationException("The exact AEP Tool descriptor is invalid or exceeds its size limit.");
        return selected;
    }

    internal async Task<StoredResource<ToolProviderResource>> CreateExactAepProviderAsync(ToolProviderResource provider,
        AepToolDiscoveryInstallation installation, CancellationToken cancellationToken)
    {
        RequireAepCreationAuthority(provider, installation);
        return await scopeOperations.WriteAsync(provider, installation.Registration.ScopeRef, AuthorizationPermissions.ResourcesWrite, async ct =>
        {
            var registration = await ReadAepCreationRegistrationAsync(installation, ct);
            if (provider.Name != registration.Name || provider.Definition.Aep != AepProvider(registration).Definition.Aep
                || provider.Definition.DisplayName != registration.Definition.DisplayName)
                throw new ResourceConcurrencyException("The approved AEP ToolProvider definition changed.");
            return await PutProviderAsync(provider, null, true, ct);
        }, cancellationToken);
    }

    internal async Task<StoredResource<ToolResource>> CreateExactAepToolAsync(ToolProviderResource provider, string providerETag,
        AepToolDiscoveryInstallation installation, ExactAepToolDiscovery selected, bool enableOnCreate, CancellationToken cancellationToken)
    {
        if (enableOnCreate && selected.RequiresStoreProfile)
            throw new ToolResourceValidationException("This AEP Tool requires a published Store profile for activation.");
        var tool = DiscoveredTool(provider, selected.Descriptor, timeProvider.GetUtcNow(), enabled: enableOnCreate);
        ValidateTool(tool);
        RequireAepCreationAuthority(tool, installation);
        var scope = installation.Registration.ScopeRef;
        return await scopeOperations.WriteAsync(tool, scope, AuthorizationPermissions.ResourcesWrite, async ct =>
        {
            _ = await ReadAepCreationRegistrationAsync(installation, ct);
            var current = await GetProviderExactAsync(scope, provider.Name, provider.Namespace, ct);
            if (current is null || current.ETag != providerETag || current.Value.Uid != provider.Uid
                || current.Value.Generation != provider.Generation || current.Value.Definition is not { Enabled: true, ProviderType: ToolProviderType.Aep }
                || current.Value.Definition.Aep?.Extension != new ResourceReference(installation.Registration.Name, scope, installation.Registration.Namespace))
                throw new ResourceConcurrencyException("The approved AEP ToolProvider revision changed.");
            return await store.PutExactAsync(scope, tool, null, true, ct);
        }, cancellationToken);
    }

    internal static ResourceGovernance AepToolAuthority(AepToolDiscoveryInstallation installation)
    {
        var registration = installation.Registration;
        return ResourceGovernance.Extension($"{registration.ScopeRef.Value}/{registration.Kind}/{registration.Namespace}/{registration.Name}",
            installation.ExtensionId, installation.ExtensionVersion);
    }

    internal static string ExactAepDescriptorDigest(DiscoveredToolDescriptor descriptor) =>
        $"sha256:{Convert.ToHexStringLower(SHA256.HashData(ToolDescriptorBytes(descriptor)))}";

    internal static string? ExactAepDescriptorDigest(ToolResource tool) => tool.Definition is { ExternalId: { } id, Schema: { } schema } definition
        ? ExactAepDescriptorDigest(new DiscoveredToolDescriptor(id, definition.DisplayName, definition.Description, schema.Input, schema.Output, definition.Metadata))
        : null;

    internal static bool AepToolDigest(string? text) => text is { Length: 71 } && text.StartsWith("sha256:", StringComparison.Ordinal)
        && text.Skip(7).All(character => char.IsAsciiDigit(character) || character is >= 'a' and <= 'f');

    private static byte[] ToolDescriptorBytes(DiscoveredToolDescriptor descriptor) => JsonSerializer.SerializeToUtf8Bytes(
        descriptor with { Metadata = new SortedDictionary<string, JsonElement>(descriptor.Metadata.ToDictionary(), StringComparer.Ordinal) },
        JsonSerializerOptions.Web);

    private void RequireAepCreationAuthority(Resource resource, AepToolDiscoveryInstallation installation)
    {
        var address = new ScopedResourceAddress(installation.Registration.ScopeRef, resource.Namespace, resource.Kind, resource.Name);
        if (resource.ScopeRef != address.ScopeRef || resource.Namespace != installation.Registration.Namespace
            || installation.Registration.Kind != ExtensionKinds.ExtensionRegistration || governance.CurrentFor(address) != AepToolAuthority(installation))
            throw new ToolResourceValidationException("Exact AEP Tool creation requires the selected installation's native authority.");
        ResourceScopePolicy.EnsureAllowed(resource, address.ScopeRef);
    }

    private async Task<ExtensionRegistrationResource> ReadAepCreationRegistrationAsync(AepToolDiscoveryInstallation installation, CancellationToken ct)
    {
        var stored = await store.GetExactAsync<ExtensionRegistrationResource>(installation.Registration, ct);
        return stored is { Value.Definition.Enabled: true } && stored.Value.Uid == installation.RegistrationUid
            && stored.Value.Generation == installation.RegistrationGeneration && stored.ETag == installation.RegistrationETag
            && stored.Value.ScopeRef == installation.Registration.ScopeRef && stored.Value.Address == installation.Registration.Address
            && stored.Value.Definition.ExpectedExtensionId == installation.ExtensionId
            ? stored.Value : throw new ResourceConcurrencyException("The approved AEP Tool registration revision changed.");
    }

    private static ToolResource DiscoveredTool(ToolProviderResource provider, DiscoveredToolDescriptor descriptor, DateTimeOffset now, bool enabled) =>
        new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ToolResourceKinds.Tool,
            Metadata = new ResourceMetadata { Name = ToolResourceName(provider.Name, descriptor.ExternalId), Namespace = provider.Namespace },
            ScopeRef = provider.ScopeRef,
            Generation = 1,
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
            Definition = new ToolResourceProperties
            {
                DisplayName = descriptor.DisplayName,
                Description = descriptor.Description,
                Provider = new ResourceReference(provider.Name, provider.ScopeRef, provider.Namespace),
                ExternalId = descriptor.ExternalId,
                Enabled = enabled,
                Discovery = new ToolDiscoveryState { Available = true, FirstSeenAt = now, LastSeenAt = now },
                Schema = new ToolSchema { Input = descriptor.InputSchema, Output = descriptor.OutputSchema },
                Metadata = descriptor.Metadata
            }
        };
}
