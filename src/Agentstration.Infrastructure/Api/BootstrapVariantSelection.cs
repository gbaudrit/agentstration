using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Models;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Web.Hosting;

internal static class BootstrapVariantSelection
{
    public static void ValidateDescriptor(string profile, BootstrapInfrastructureChoice? choice, IReadOnlyList<string> resourceFiles)
    {
        if (choice is null) return;
        if (choice.Variants is not { Count: > 0 })
            throw Invalid($"Profile '{profile}' must declare at least one infrastructure variant.");

        var files = resourceFiles.ToHashSet(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.Ordinal);
        HashSet<BootstrapModelRole>? requiredRoles = null;
        foreach (var variant in choice.Variants)
        {
            if (variant is null || !ValidName(variant.Name) || !names.Add(variant.Name))
                throw Invalid($"Profile '{profile}' must declare unique infrastructure variant names.");
            if (variant.ResourceFiles is null || variant.ResourceFiles.Any(file => !files.Contains(file))
                || variant.ResourceFiles.Distinct(StringComparer.Ordinal).Count() != variant.ResourceFiles.Count)
                throw Invalid($"Infrastructure variant '{profile}/{variant.Name}' must name existing manifest files once.");
            if (variant.UnitRoots?.Any(root => root?.Pin is null) == true)
                throw Invalid($"Infrastructure variant '{profile}/{variant.Name}' has an invalid unit declaration.");
            if (variant.ProviderContributionId is { } contribution && !ValidName(contribution))
                throw Invalid($"Infrastructure variant '{profile}/{variant.Name}' has an invalid Model Provider contribution.");
            if (variant.ModelRoles is null || variant.ModelRoles.Any(role => role is null || !Enum.IsDefined(role.Role)
                || role.ModelProfile is null || !ValidName(role.ModelProfile.Name)))
                throw Invalid($"Infrastructure variant '{profile}/{variant.Name}' must declare exact typed model roles.");

            var roles = variant.ModelRoles.Select(role => role.Role).ToHashSet();
            requiredRoles ??= roles;
            if (roles.Count != variant.ModelRoles.Count || !requiredRoles.SetEquals(roles))
                throw Invalid($"Infrastructure variants of '{profile}' must supply the same model roles exactly once.");
        }
        if (choice.DefaultVariant is { } declared && !names.Contains(declared))
            throw Invalid($"Profile '{profile}' has an undeclared default infrastructure variant.");
    }

    public static IReadOnlyList<LoadedBootstrapProfile> Select(IReadOnlyList<LoadedBootstrapProfile> profiles,
        string? explicitVariant, out string? activeVariant)
    {
        foreach (var profile in profiles)
            if (profile.VariantOverride is { } value && profile.Summary.Infrastructure?.Variants.Any(variant => variant.Name == value) != true)
                throw Invalid($"Profile '{profile.Summary.Name}' does not declare infrastructure variant '{value}'.");

        var choices = profiles.Where(profile => profile.Summary.Infrastructure is not null).ToArray();
        if (choices.Length == 0)
        {
            if (explicitVariant is not null) throw Invalid("The selected profiles do not declare an infrastructure choice.");
            activeVariant = null;
            return profiles;
        }

        var selected = explicitVariant ?? AgreedChoice(choices.Select(profile => profile.VariantOverride))
            ?? AgreedChoice(choices.Select(profile => profile.Summary.Infrastructure!.DefaultVariant))
            ?? throw Invalid("Select one infrastructure variant before previewing these profiles.");
        activeVariant = selected;
        return profiles.Select(profile => Apply(profile, selected)).ToArray();
    }

    public static IReadOnlyList<BootstrapProfileUnitRoot> UnitRoots(LoadedBootstrapProfile profile) =>
        [.. profile.CompositionRevision?.UnitRoots ?? profile.Summary.UnitRoots ?? [], .. profile.SelectedVariant?.UnitRoots ?? []];

    public static string? Active(IEnumerable<LoadedBootstrapProfile> profiles) =>
        profiles.Select(profile => profile.SelectedVariant?.Name).FirstOrDefault(name => name is not null);

    public static void ValidateRoleTargets(IReadOnlyList<LoadedBootstrapProfile> profiles, BootstrapProfileScope scope,
        BootstrapApplicationTarget? target)
    {
        var roles = Roles(profiles).ToArray();
        if (roles.Length == 0) return;
        var consumerScope = BootstrapExtensionReferencePreparation.ConsumerScope(new(string.Empty, string.Empty, scope, target));
        var modelProfiles = profiles.SelectMany(profile => profile.Resources).Select(source => source.Resource)
            .Where(resource => resource.Kind == ModelResourceKinds.ModelProfile)
            .Select(resource => (resource.Metadata.Namespace, resource.Metadata.Name)).ToHashSet();
        foreach (var group in roles.GroupBy(role => role.Role))
        {
            if (group.Any(role => role.ModelProfile.ScopeRef is { } owner && owner != consumerScope))
                throw Invalid($"Infrastructure role '{group.Key}' must reference a Model Profile in the application target.");
            var addresses = group.Select(role => (role.ModelProfile.Namespace ?? ResourceNamespace.Default, role.ModelProfile.Name)).Distinct().ToArray();
            if (addresses.Length != 1 || !modelProfiles.Contains(addresses[0]))
                throw Invalid($"Infrastructure role '{group.Key}' must have one Model Profile among the active roots.");
        }
    }

    public static async Task ValidateCapabilitiesAsync(IReadOnlyList<LoadedBootstrapProfile> profiles, BootstrapResourceDocument resource,
        ResourceScopeRef consumerScope, ModelProfileManagementService? modelProfiles, CancellationToken cancellationToken,
        bool prospective = false)
    {
        if (resource.Kind != ModelResourceKinds.ModelProfile) return;
        var roles = Roles(profiles).Where(role => role.ModelProfile.Name == resource.Metadata.Name
            && (role.ModelProfile.Namespace ?? ResourceNamespace.Default) == resource.Metadata.Namespace)
            .Select(role => role.Role).Distinct().ToArray();
        if (roles.Length == 0) return;
        if (modelProfiles is null) throw Invalid("Infrastructure model capability resolution is unavailable.");
        var existing = prospective ? null
            : await modelProfiles.GetExactAsync(consumerScope, resource.Metadata.Namespace, resource.Metadata.Name, cancellationToken);
        var model = existing?.Value ?? (WorkspaceBootstrapResource.Parse<ModelProfileResource>(resource) with { ScopeRef = consumerScope });
        var resolution = await modelProfiles.ResolveAsync(model, cancellationToken, includeCapabilityDiagnostics: true);
        var requiredContributions = profiles.Select(profile => profile.SelectedVariant).OfType<BootstrapInfrastructureVariant>()
            .Where(variant => variant.ModelRoles.Any(role => role.ModelProfile.Name == resource.Metadata.Name
                && (role.ModelProfile.Namespace ?? ResourceNamespace.Default) == resource.Metadata.Namespace))
            .Select(variant => variant.ProviderContributionId).OfType<string>();
        if (requiredContributions.Any(contribution => contribution != resolution.Provider?.ContributionId))
            throw Invalid($"Active Model Profile '{model.Name}' does not use a Model Provider for the selected infrastructure variant.");
        foreach (var role in roles)
            if (!SupportsRole(role, resolution))
                throw Invalid($"Active Model Profile '{model.Name}' does not have the capability required by infrastructure role '{role}'.");
    }

    internal static bool SupportsRole(BootstrapModelRole role, ModelProfileResolution resolution) =>
        resolution.Status == "available" && resolution.EffectiveCapabilities is { } capabilities && (role switch
        {
            BootstrapModelRole.ToolChat => capabilities.Tools.Support is CapabilitySupport.Native or CapabilitySupport.Emulated,
            BootstrapModelRole.JsonClassification => capabilities.StructuredOutput.Support is CapabilitySupport.Native or CapabilitySupport.Emulated,
            _ => false
        });

    private static LoadedBootstrapProfile Apply(LoadedBootstrapProfile profile, string selected)
    {
        if (profile.Summary.Infrastructure is not { } choice) return profile;
        var variant = choice.Variants.SingleOrDefault(value => value.Name == selected)
            ?? throw Invalid($"Profile '{profile.Summary.Name}' does not declare infrastructure variant '{selected}'.");
        var conditional = choice.Variants.SelectMany(value => value.ResourceFiles).ToHashSet(StringComparer.Ordinal);
        var active = variant.ResourceFiles.ToHashSet(StringComparer.Ordinal);
        var resources = profile.Resources.Where(resource => resource.ResourceFile is not { } file
            || !conditional.Contains(file) || active.Contains(file)).ToArray();
        var addresses = new HashSet<ResourceAddress>();
        foreach (var resource in resources.Select(source => source.Resource))
            if (!addresses.Add(new(resource.Metadata.Namespace, resource.Kind, resource.Metadata.Name)))
                throw Invalid($"Infrastructure variant '{profile.Summary.Name}/{selected}' contains incompatible declarations for '{resource.Kind}/{resource.Metadata.Name}'.");
        var activeProfile = profile with
        {
            Resources = resources,
            Summary = profile.Summary with { ResourceCount = resources.Length, Topology = BootstrapProfileCatalog.ReadTopology(resources) },
            SelectedVariant = variant
        };
        var usedBindings = BootstrapExtensionReferencePreparation.UsedBindings(activeProfile);
        return activeProfile with { Summary = activeProfile.Summary with { Bindings = profile.Summary.Bindings.Where(binding => usedBindings.Contains(binding.Name)).ToArray() } };
    }

    private static IEnumerable<BootstrapInfrastructureModelRole> Roles(IEnumerable<LoadedBootstrapProfile> profiles) =>
        profiles.SelectMany(profile => profile.SelectedVariant?.ModelRoles ?? []);

    private static string? AgreedChoice(IEnumerable<string?> values)
    {
        var choices = values.OfType<string>().Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return choices.Length > 1 ? throw Invalid("The selected profiles specify conflicting infrastructure variants.") : choices.SingleOrDefault();
    }

    private static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name) && name == name.Trim()
        && name is not ("." or "..") && !name.Any(character => char.IsControl(character) || character is '/' or '\\');

    private static DeclarativeBootstrapException Invalid(string message) => new(message);
}
