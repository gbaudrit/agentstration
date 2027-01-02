using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Models;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Web.Hosting;

public sealed partial class DeclarativeBootstrapService
{
    internal async Task<IReadOnlyDictionary<(string Profile, ScopedResourceAddress Address), ModelProfileResource>>
        PreparePackVariantModelsAsync(BootstrapProfileSelection selection, ResourceScopeRef workspace, Guid actor,
            CancellationToken cancellationToken)
    {
        await using var loaded = await LoadAsync(selection, cancellationToken, BootstrapStartupPhase.All);
        var profiles = loaded.Profiles.Where(profile => profile.CompositionRevision?.Pack is not null).ToArray();
        var fingerprints = new List<string>();
        var bindings = await ResolveBindingsAsync(profiles, selection, fingerprints, cancellationToken);
        var results = new Dictionary<(string, ScopedResourceAddress), ModelProfileResource>();
        var planning = new BootstrapPlanningContext();
        foreach (var profile in profiles)
        {
            var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath,
                profile.Summary.Scope, selection.Target)
            {
                ActorPrincipalId = actor,
                Inputs = selection.Inputs ?? []
            };
            foreach (var source in profile.Resources.Where(item => item.Resource.Kind == ModelResourceKinds.ModelProfile))
            {
                var address = new ScopedResourceAddress(workspace, source.Resource.Metadata.Namespace,
                    source.Resource.Kind, source.Resource.Metadata.Name);
                var document = ResolveResource(source, profile, bindings);
                document = await extensionPreparation.ResolveDocumentAsync(document, handlers[document.Kind].ExtensionReferencePaths,
                    workspace, fingerprints, cancellationToken);
                if (resourcePreparation is not null)
                {
                    var prepared = await resourcePreparation.PrepareAsync(document, operation, planning, applying: false,
                        [], fingerprints, cancellationToken);
                    if (prepared.Deferred) continue;
                    document = prepared.Document;
                }
                results.Add((profile.Summary.Name, address), WorkspaceBootstrapResource.Parse<ModelProfileResource>(document) with
                {
                    ScopeRef = workspace
                });
            }
        }
        return results;
    }

    internal async Task<StoreProducerBindingInput?> ReadPackVariantStoreProducerAsync(BootstrapProfileSelection selection,
        BootstrapPackProfilePin supplier, ScopedResourceAddress address, CancellationToken cancellationToken)
    {
        if (!handlers.TryGetValue(address.Kind, out var owner) || owner is not StoreProducerBootstrapResourceHandler handler)
            return null;
        await using var loaded = await LoadAsync(selection, cancellationToken, BootstrapStartupPhase.All);
        var profile = loaded.Profiles.SingleOrDefault(item => item.CompositionRevision?.Pack == supplier);
        var source = profile?.Resources.SingleOrDefault(item => item.Resource.Kind == address.Kind
            && item.Resource.Metadata.Name == address.Name && item.Resource.Metadata.Namespace == address.Namespace);
        if (profile is null || source is null) return null;
        var fingerprints = new List<string>();
        var bindings = await ResolveBindingsAsync(loaded.Profiles, selection, fingerprints, cancellationToken);
        var document = ResolveResource(source, profile, bindings);
        var operation = new BootstrapResourceOperationContext(profile.Summary.Name, profile.DirectoryPath, profile.Summary.Scope, selection.Target);
        var (_, input) = await handler.ReadApprovedAsync(document, operation, cancellationToken);
        return input;
    }

    internal async Task<ModelProfileResolution?> ResolvePackVariantModelAsync(ModelProfileResource definition,
        CancellationToken cancellationToken) => modelProfiles is null
        ? null
        : await modelProfiles.ResolveAsync(definition, cancellationToken, includeCapabilityDiagnostics: true);
}
