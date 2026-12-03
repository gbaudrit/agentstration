using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Extensions.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.SystemGraph.Contracts;

namespace Agentstration.Models;

public sealed class ModelSystemGraphContributor(IResourceStore resources, IResourceIdentityCatalog identities,
    IResourceReferenceResolver references) : ISystemGraphContributor
{
    private static readonly JsonSerializerOptions NativeJson = new(JsonSerializerDefaults.Web);
    public string Family => "models-and-runtime-profiles";
    public SystemGraphContributorCoverage Coverage => new(Family,
        ["model-runtime-profile-definitions", "model-profile-provider-bindings", "model-provider-extension-bindings"], ["provider-execution-availability"]);

    public async IAsyncEnumerable<SystemGraphContribution> ReadAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ModelProfileResource>(resources, scope, ModelResourceKinds.ModelProfile, cancellationToken))
        {
            var profile = stored.Value;
            var builder = new SystemGraphContributionBuilder(ResourceSystemGraph.Node(profile) with { DisplayName = profile.Definition.DisplayName }, identities);
            var requirement = new ModelProfileResourceGraphFamily().Describe(JsonSerializer.SerializeToElement(profile.Definition, NativeJson)).Requirements.Single();
            var declared = requirement.References.Single().Resource;
            var provider = await ResolveAsync<ModelProviderResource>(declared, profile.Namespace, requirement.TargetKind, scope, cancellationToken);
            if (provider is not null)
                await builder.PinAsync(provider.Value.Uid, requirement.SourceField, cancellationToken, kind: "declared-reference", resolution: declared.ScopeRef is null ? "owner-relative" : "exact-owner");
            yield return builder.Build();
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<ModelProviderResource>(resources, scope, ModelResourceKinds.ModelProvider, cancellationToken))
        {
            var provider = stored.Value;
            var builder = new SystemGraphContributionBuilder(ResourceSystemGraph.Node(provider) with { DisplayName = provider.Definition.DisplayName }, identities);
            var requirement = new ModelProviderResourceGraphFamily().Describe(JsonSerializer.SerializeToElement(provider.Definition, NativeJson)).Requirements.Single();
            var declared = requirement.References.Single().Resource;
            var extension = await ResolveAsync<ExtensionRegistrationResource>(declared, provider.Namespace, requirement.TargetKind, scope, cancellationToken);
            if (extension is not null)
                await builder.PinAsync(extension.Value.Uid, requirement.SourceField, cancellationToken, kind: "declared-reference", resolution: declared.ScopeRef is null ? "owner-relative" : "exact-owner");
            var contribution = builder.Build();
            // The Models family supplies only metadata for the registration it explicitly references.
            // Execution availability, endpoint/credential values and provider discovery are not read.
            yield return extension is null ? contribution : contribution with
            {
                Nodes = [.. contribution.Nodes, ResourceSystemGraph.Node(extension.Value) with { DisplayName = extension.Value.Definition.DisplayName }]
            };
        }
        await foreach (var stored in ResourceSystemGraph.ReadAsync<RuntimeProfileResource>(resources, scope, RuntimeProfileResourceKinds.RuntimeProfile, cancellationToken))
            yield return new([ResourceSystemGraph.Node(stored.Value) with { DisplayName = stored.Value.Definition.DisplayName }], []);
    }

    private async Task<StoredResource<T>?> ResolveAsync<T>(ResourceReference reference, ResourceNamespace ownerNamespace,
        string kind, ResourceScopeRef owner, CancellationToken ct) where T : Resource
    {
        try { return await references.ResolveAsync<T>(reference, ownerNamespace, kind, owner, ct); }
        catch (ResourceReferenceAmbiguousException) { return null; }
        catch (ResourceReferenceOutsideScopeException) { return null; }
    }
}
