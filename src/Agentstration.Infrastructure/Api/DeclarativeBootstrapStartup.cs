using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Web.Hosting;

public sealed record BootstrapInitialApplication
{
    public IReadOnlyList<string> Profiles { get; init; } = [];
    public string TargetLevel { get; init; } = "/instance";
    public IReadOnlyList<BootstrapInitialBinding> Bindings { get; init; } = [];
}

public sealed record BootstrapInitialProfileReference
{
    public string Path { get; init; } = string.Empty;
    public string TargetLevel { get; init; } = "/instance";
    public IReadOnlyList<BootstrapInitialBinding> Bindings { get; init; } = [];
}

/// <summary>Configuration-only selection, converted to the ordinary typed Bootstrap binding before execution.</summary>
public sealed record BootstrapInitialBinding
{
    public string Profile { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Target { get; init; } = string.Empty;
    public string Namespace { get; init; } = "default";
    public string? ScopeRef { get; init; }
}

internal enum BootstrapStartupPhase { All, Topology, Policies, Administration, Resources }

public sealed partial class DeclarativeBootstrapService
{
    private static bool IsTopology(string kind) => kind is
        "PlatformAdministrator" or "Tenant" or "Workspace" or "PrincipalDefaultContext";

    private bool Includes(BootstrapStartupPhase phase, BootstrapResourceDocument resource) => phase switch
    {
        BootstrapStartupPhase.All => true,
        BootstrapStartupPhase.Topology => IsTopology(resource.Kind),
        BootstrapStartupPhase.Policies => resource.Kind == ExtensionKinds.ExtensionEnrollmentPolicy,
        BootstrapStartupPhase.Administration => handlers.TryGetValue(resource.Kind, out var handler) && handler.IsAdministration(resource),
        BootstrapStartupPhase.Resources => !IsTopology(resource.Kind) && resource.Kind != ExtensionKinds.ExtensionEnrollmentPolicy
            && !(handlers.TryGetValue(resource.Kind, out var owner) && owner.IsAdministration(resource)),
        _ => false
    };

    internal void ValidateStartupProfiles(IReadOnlyList<LoadedBootstrapProfile> profiles)
    {
        if (profiles.Count == 0) throw new DeclarativeBootstrapException("An initial Bootstrap application requires profiles.");
        var scope = profiles[0].Summary.Scope;
        foreach (var profile in profiles)
        {
            if (profile.Summary.Scope != scope)
                throw new DeclarativeBootstrapException("Profiles in one initial application must have the same scope.");
            foreach (var source in profile.Resources)
            {
                if (!handlers.TryGetValue(source.Resource.Kind, out var handler))
                    throw new DeclarativeBootstrapException($"Unknown bootstrap resource kind '{source.Resource.Kind}' in '{source.Location}'.");
                if (!handler.SupportsProfileScope(scope))
                    throw new DeclarativeBootstrapException($"Resource '{source.Location}' is incompatible with profile scope '{scope}'.");
            }
            // Structural selector validation needs no existing target or extension.
            _ = BootstrapExtensionReferencePreparation.Requirements(profile,
                new(profile.Summary.Name, profile.DirectoryPath, BootstrapProfileScope.Instance), handlers, []);
        }
    }
}
