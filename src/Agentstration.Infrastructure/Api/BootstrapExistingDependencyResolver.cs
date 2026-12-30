using System.Globalization;
using Agentstration.Agents;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Parameters;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Secrets;

namespace Agentstration.Web.Hosting;

internal sealed class BootstrapExistingDependencyResolver(IResourceStore store, IResourceAccessPolicyService access,
    DescendantResourceUseAuthorizer descendantUse, IResourceManifestBindingReferenceResolver bindings,
    IAgentResourceQueries agentRevisions) : IResourceGraphExternalResolver
{
    public async Task<ResourceGraphExternalTarget?> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken)
    {
        ResourceGraphExternalTarget? resolved = null;
        foreach (var scope in lookup.VisibleScopes.Where(scope => lookup.Reference.Resource.ScopeRef is null || scope == lookup.Reference.Resource.ScopeRef).Distinct())
        {
            var address = new ScopedResourceAddress(scope, lookup.Reference.Resource.Namespace ?? lookup.Consumer.Namespace,
                lookup.TargetKind, lookup.Reference.Resource.Name);
            ResourceGraphExternalTarget? candidate;
            try
            {
                candidate = await ResolveExactAsync(lookup, address, cancellationToken);
            }
            catch (Exception exception) when (exception is AuthorizationDeniedException or ResourceScopeAccessDeniedException)
            {
                continue;
            }
            if (candidate is null) continue;
            if (resolved is not null)
                throw new ResourceGraphExternalAmbiguousException();
            resolved = candidate;
        }
        return resolved;
    }

    private async Task<ResourceGraphExternalTarget?> ResolveExactAsync(ResourceGraphLookup lookup, ScopedResourceAddress address,
        CancellationToken cancellationToken)
    {
        switch (address.Kind)
        {
            case ParameterResourceKinds.Parameter:
            case SecretResourceKinds.Secret:
                var native = await bindings.ResolveAsync(lookup.Consumer, new(address.ScopeRef, address.Namespace, address.Kind,
                    address.Name, lookup.Reference.Version), cancellationToken);
                return native is not null ? new(address, new(native.Uid, native.Generation, native.ETag, native.Version), []) : null;
            case ConnectedServiceResourceKinds.ConnectedServiceType:
                var service = await store.GetExactAsync<ConnectedServiceTypeResource>(address, cancellationToken);
                if (service is not { Value.Definition.Enabled: true }
                    || !await descendantUse.CanUseAsync(address.ScopeRef, lookup.Consumer.ScopeRef, service.Value.Definition.UsePolicy, cancellationToken))
                    return null;
                return await AuthorizedAsync(service, lookup, address, service.Value.Definition.Versions.Select(value => value.Version).ToArray(), cancellationToken);
            case AgentResourceKinds.Agent:
                var agent = await store.GetExactAsync<AgentResource>(address, cancellationToken);
                if (agent is null) return null;
                var publications = Array.Empty<string>();
                var version = lookup.Reference.Version;
                if (version is not null && long.TryParse(version, NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
                    && await agentRevisions.FindRevisionAsync(agent.Value.Uid, generation, cancellationToken) is { } revision
                    && revision.Value.ScopeRef == address.ScopeRef && revision.Value.AgentUid == agent.Value.Uid
                    && revision.Value.AgentVersion.ToString(CultureInfo.InvariantCulture) == version)
                    publications = [version];
                return await AuthorizedAsync(agent, lookup, address, publications, cancellationToken);
            case RuntimeProfileResourceKinds.RuntimeProfile:
                return await AuthorizedAsync(await store.GetExactAsync<RuntimeProfileResource>(address, cancellationToken), lookup, address, [], cancellationToken);
            case ModelResourceKinds.ModelProfile:
                return await AuthorizedAsync(await store.GetExactAsync<ModelProfileResource>(address, cancellationToken), lookup, address, [], cancellationToken);
            case ModelResourceKinds.ModelProvider:
                return await AuthorizedAsync(await store.GetExactAsync<ModelProviderResource>(address, cancellationToken), lookup, address, [], cancellationToken);
            default:
                return null;
        }
    }

    private async Task<ResourceGraphExternalTarget?> AuthorizedAsync<T>(StoredResource<T>? stored, ResourceGraphLookup lookup,
        ScopedResourceAddress address, IReadOnlyList<string> publications, CancellationToken cancellationToken) where T : Resource
    {
        if (stored is null) return null;
        var resource = stored.Value;
        if (resource.ScopeRef != address.ScopeRef || resource.Address != address.Address || resource.Uid == Guid.Empty || resource.Generation < 1)
            return null;
        var identity = new ResourceAccessIdentity(resource.Uid, address.ScopeRef, address.Namespace, address.Kind, resource.Generation);
        var decision = await access.EvaluateReadOnlyAsync(identity, lookup.Consumer.ScopeRef, ResourceAccessAction.Use, cancellationToken);
        var version = lookup.Reference.Version is { } selected && publications.Contains(selected, StringComparer.Ordinal) ? selected : null;
        return decision.Allowed ? new(address, new(resource.Uid, resource.Generation, stored.ETag, version), publications) : null;
    }
}
