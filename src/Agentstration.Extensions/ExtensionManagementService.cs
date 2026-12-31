using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Extensions.Contracts;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Extensions;

public sealed record ExtensionOptionUsage(
    string ProfileName,
    string ProfileNamespace,
    string OptionSet,
    string Version,
    string SchemaDigest,
    string Status,
    IReadOnlyList<string> Issues);

public sealed record ExtensionProviderBinding(
    string Name,
    string Namespace,
    string ContributionId);

public sealed record ExtensionValueRequirement(
    string ContributionKind,
    string ContributionId,
    string Id,
    bool Required,
    string ValueType,
    string Protection,
    string? Description,
    string? Format = null,
    IReadOnlyList<JsonElement>? AllowedValues = null);

public sealed record ExtensionView(
    string RegistrationName,
    string RegistrationNamespace,
    Uri Endpoint,
    string Status,
    ExtensionIdentity? Extension,
    IReadOnlyList<ExtensionContribution> Contributions,
    IReadOnlyList<ExtensionOptionSet> OptionSets,
    IReadOnlyList<ExtensionOptionUsage> Usages,
    IReadOnlyList<ExtensionProviderBinding> Providers,
    string? Details,
    string DiscoverySource,
    bool RegistrationEnabled,
    AepEnrollmentMode EnrollmentMode,
    ResourceScopeRef? RegistrationScopeRef,
    string RegistrationDisplayName,
    IReadOnlyList<ExtensionValueRequirement> ValueRequirements,
    IReadOnlyList<ExtensionBundleInstallationResource> BundleInstallations);

public sealed class ExtensionManagementService(
    IModelProviderConfigurationStore providers,
    ModelProfileManagementService profiles,
    IEnumerable<IExtensionInspector> inspectors,
    ExtensionRegistrationManagementService registrations,
    IResourceStore store,
    IAepOptionSetLifecycle? optionLifecycle = null)
{
    public async Task<IReadOnlyList<ExtensionView>> ListAsync(CancellationToken cancellationToken) =>
        await DescribeAsync(await registrations.ListAsync(cancellationToken), cancellationToken);

    public async Task<IReadOnlyList<ExtensionView>> ListCataloguedAsync(CancellationToken cancellationToken) =>
        await DescribeAsync(await registrations.ListCataloguedAsync(cancellationToken), cancellationToken);

    internal async Task<IReadOnlyList<ExtensionView>> DescribeAsync(
        IReadOnlyList<StoredResource<ExtensionRegistrationResource>> candidates, CancellationToken cancellationToken)
    {
        var configurations = await providers.ListAsync(cancellationToken);
        var profileResources = await profiles.ListAsync(cancellationToken);
        var views = new List<ExtensionView>();
        foreach (var registration in candidates.OrderBy(value => value.Value.Name, StringComparer.Ordinal))
        {
            var resource = registration.Value;
            var endpoint = resource.Definition.Endpoint;
            var bindings = configurations.Where(provider => References(provider, resource)).ToArray();
            var inspector = inspectors.SingleOrDefault(value => value.CanInspectEndpoint(endpoint));
            var inspection = inspector is null
                ? new ExtensionInspection(resource.Name, endpoint, "unknown", null, [], [], "No extension inspector is registered.")
                : resource.Definition.Enabled
                    ? await inspector.InspectAsync(resource, cancellationToken)
                    : new ExtensionInspection(resource.Name, endpoint, "disabled", null, [], [], "The extension registration is disabled.");
            if (inspection.Extension is not null
                && resource.Definition.ExpectedExtensionId is { Length: > 0 } expectedId
                && !string.Equals(inspection.Extension.Id, expectedId, StringComparison.Ordinal))
            {
                inspection = inspection with
                {
                    Status = "incompatible",
                    Details = $"Expected extension '{expectedId}', but endpoint reports '{inspection.Extension.Id}'."
                };
            }
            var usages = bindings.SelectMany(provider => profileResources
                .Where(value => References(value.Value, provider))
                .SelectMany(value => InspectUsage(value.Value, provider, inspection.Status, inspection.OptionSets)))
                .ToArray();
            var status = string.Equals(inspection.Status, "available", StringComparison.Ordinal)
                && usages.Any(value => string.Equals(value.Status, "incompatible", StringComparison.Ordinal))
                ? "incompatible"
                : inspection.Status;
            var installations = resource.ScopeRef is { } scopeRef
                ? (await store.ListExactAsync<ExtensionBundleInstallationResource>(scopeRef,
                    ExtensionKinds.ExtensionBundleInstallation, 0, 1000, cancellationToken))
                    .Where(value => value.Value.Definition.Registration == new ResourceReference(
                        resource.Name, scopeRef, resource.Namespace))
                    .Select(value => value.Value)
                    .OrderBy(value => value.Definition.BundleId, StringComparer.Ordinal)
                    .ThenBy(value => value.Definition.BundleVersion, StringComparer.Ordinal)
                    .ToArray()
                : [];
            views.Add(new ExtensionView(
                resource.Name,
                resource.Namespace.Value,
                endpoint,
                status,
                inspection.Extension,
                inspection.Contributions.Concat(installations.Select(value => new ExtensionContribution(
                        AepContributionKinds.DataSourceProfileBundle, value.Definition.BundleId)))
                    .Concat(installations.SelectMany(value => value.Definition.ToolBindings.Keys)
                        .Select(value => new ExtensionContribution(AepContributionKinds.Tool, value)))
                    .DistinctBy(value => (value.Kind, value.Id)).ToArray(),
                await WithOptionLifecycleAsync(resource.Uid, inspection.OptionSets, cancellationToken),
                usages,
                bindings.Select(value => new ExtensionProviderBinding(value.Name, value.Namespace.Value, value.ContributionId)).ToArray(),
                inspection.Details,
                resource.Definition.Source.ToString().ToLowerInvariant(),
                resource.Definition.Enabled,
                resource.Definition.EnrollmentMode,
                resource.ScopeRef,
                resource.Definition.DisplayName,
                (inspection.ValueRequirements ?? []).Select(MapRequirement).ToArray(),
                installations));
        }
        return views;
    }

    private async Task<IReadOnlyList<ExtensionOptionSet>> WithOptionLifecycleAsync(Guid registrationUid,
        IReadOnlyList<ExtensionOptionSet> sets, CancellationToken cancellationToken)
    {
        if (optionLifecycle is null || registrationUid == Guid.Empty || sets.Count == 0) return sets;
        var result = new List<ExtensionOptionSet>(sets.Count);
        foreach (var set in sets)
        {
            var versions = new List<ExtensionOptionSetVersion>(set.Versions.Count);
            foreach (var version in set.Versions)
            {
                try
                {
                    var lifecycle = await optionLifecycle.FindAsync(registrationUid, set.ContributionKind, set.ContributionId,
                        set.Scope, set.Id, version.Version, version.SchemaDigest, cancellationToken);
                    versions.Add(lifecycle is null ? version : version with
                    {
                        IsListed = lifecycle.State.IsListed,
                        Deprecated = version.Deprecated || lifecycle.State.IsDeprecated,
                        LifecycleUid = lifecycle.State.Target.Uid
                    });
                }
                catch (ResourceLifecycleException exception) when (exception.Code == "aep_option_set_attestation_changed")
                {
                    versions.Add(version with { IsListed = false });
                }
            }
            result.Add(set with { Versions = versions });
        }
        return result;
    }

    private static ExtensionValueRequirement MapRequirement(AepValueRequirement requirement) => new(
        requirement.ContributionKind,
        requirement.ContributionId,
        requirement.Id,
        requirement.Required,
        requirement.Type switch
        {
            AepValueType.Text => "string",
            AepValueType.WholeNumber => "integer",
            AepValueType.DecimalNumber => "number",
            AepValueType.Logical => "boolean",
            _ => "unknown"
        },
        requirement.Protection.ToString().ToLowerInvariant(),
        requirement.Description,
        requirement.Format,
        requirement.AllowedValues?.Select(value => value.Clone()).ToArray());

    private static bool References(ModelProviderConfiguration provider, ExtensionRegistrationResource registration)
    {
        var address = provider.Extension.Resolve(provider.Namespace, ExtensionKinds.ExtensionRegistration);
        return address.Namespace == registration.Namespace
            && string.Equals(address.Name, registration.Name, StringComparison.Ordinal);
    }

    private static bool References(ModelProfileResource profile, ModelProviderConfiguration provider)
    {
        var address = profile.Definition.Provider.Resolve(profile.Namespace, ModelResourceKinds.ModelProvider);
        return address.Namespace == provider.Namespace
            && string.Equals(address.Name, provider.Name, StringComparison.Ordinal);
    }

    private static IEnumerable<ExtensionOptionUsage> InspectUsage(
        ModelProfileResource profile,
        ModelProviderConfiguration provider,
        string inspectionStatus,
        IReadOnlyList<ExtensionOptionSet> optionSets)
    {
        if (!profile.Definition.ProviderOptions.TryGetValue(provider.ContributionId, out var options)) yield break;
        var issues = new List<string>();
        if (string.IsNullOrWhiteSpace(options.OptionSet)
            || string.IsNullOrWhiteSpace(options.Version)
            || string.IsNullOrWhiteSpace(options.SchemaDigest))
        {
            issues.Add("These provider options use the legacy unversioned shape and must be migrated explicitly.");
            yield return new ExtensionOptionUsage(
                profile.Name,
                profile.Namespace.Value,
                options.OptionSet,
                options.Version,
                options.SchemaDigest,
                "incompatible",
                issues);
            yield break;
        }
        if (!string.Equals(inspectionStatus, "available", StringComparison.Ordinal))
        {
            yield return new ExtensionOptionUsage(
                profile.Name,
                profile.Namespace.Value,
                options.OptionSet,
                options.Version,
                options.SchemaDigest,
                "unverified",
                ["The option contract cannot be verified while the extension is unavailable."]);
            yield break;
        }
        var optionSet = optionSets.SingleOrDefault(value =>
            string.Equals(value.Id, options.OptionSet, StringComparison.Ordinal)
            && string.Equals(value.ContributionId, provider.ContributionId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(value.Scope, ExtensionOptionScopes.ModelProfile, StringComparison.Ordinal));
        var version = optionSet?.Versions.SingleOrDefault(value => string.Equals(value.Version, options.Version, StringComparison.Ordinal));
        if (optionSet is null) issues.Add($"Option set '{options.OptionSet}' is no longer supported.");
        else if (version is null) issues.Add($"Version '{options.Version}' is no longer supported.");
        else
        {
            if (!string.Equals(version.SchemaDigest, options.SchemaDigest, StringComparison.Ordinal))
                issues.Add("The persisted schema digest does not match the extension contract.");
            issues.AddRange(ExtensionOptionSchemaValidator.Validate(options.Values, version.Schema).Select(value => value.Message));
        }
        yield return new ExtensionOptionUsage(
            profile.Name,
            profile.Namespace.Value,
            options.OptionSet,
            options.Version,
            options.SchemaDigest,
            issues.Count == 0 ? "supported" : "incompatible",
            issues);
    }
}
