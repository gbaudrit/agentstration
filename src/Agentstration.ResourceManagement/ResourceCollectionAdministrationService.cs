using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.ResourceManagement;

/// <summary>Initializes local defaults without replacing an administrator's saved decisions.</summary>
public sealed class ResourceCollectionAdministrationService(ResourceRelatedAccessService related,
    IResourceIdentityCatalog identities, IResourceAccessPolicyService policies, IResourceScopeOperations operations,
    IResourceOperationalStateStore states, IResourceCollectionRuleStore rules)
{
    public async Task<StoredResourceCollectionRule?> GetDefaultsAsync(Guid parentUid, CancellationToken token)
    {
        var snapshot = await related.GetAsync(parentUid, token);
        return await rules.GetAsync(snapshot.Parent, token);
    }

    public async Task<StoredResourceCollectionRule> PutDefaultsAsync(Guid parentUid, ResourceCollectionRuleRequest request,
        string? ifMatch, CancellationToken token)
    {
        if (request.Rule is null || request.Rule.Parent is null) throw Invalid("A reviewed collection rule is required.");
        var snapshot = await related.GetAsync(parentUid, token);
        if (request.MembershipToken != snapshot.MembershipToken) throw new ResourceConcurrencyException("The collection membership changed.");
        var current = await identities.GetIdentityByUidAsync(parentUid, token);
        if (current is null || !ResourceAccessGraph.Matches(request.Rule.Parent, current)) throw Invalid("The parent identity does not match.");
        var members = snapshot.Resources.ToDictionary(value => value.Resource.Uid);
        foreach (var selection in new[] { request.Rule.AccessMembers, request.Rule.ActivationMembers })
            if (selection is not null && (selection.Count > 1000 || selection.Distinct().Count() != selection.Count || selection.Any(uid => !members.ContainsKey(uid))))
                throw Invalid("Defaults require exact verified member identities.");
        if (request.Rule.ActivationMembers?.Any(uid => !members[uid].CanActivate) == true)
            throw Invalid("The activation selection contains unsupported members.");
        if (request.Rule.Access is { } access)
        {
            if (access.Resource is null || !ResourceAccessGraph.Matches(access.Resource, current)) throw Invalid("The access template parent does not match.");
            await policies.ValidateAsync(access, token);
        }
        var rule = request.Rule with { Parent = snapshot.Parent,
            Access = request.Rule.Access is { } template ? template with { Resource = snapshot.Parent } : null };
        return await operations.WriteAsync(current.Kind, current.ScopeRef, "resources/write",
            ct => rules.PutAsync(rule, ifMatch, ct), token);
    }

    public Task<bool> InitializeActivationAsync(ResourceAccessIdentity resource, bool relatedResources,
        bool includeFuture, bool enabled, CancellationToken token) =>
        InitializeActivationAsync(resource, relatedResources, includeFuture, enabled, null, token);

    public async Task<bool> InitializeActivationAsync(ResourceAccessIdentity resource, bool relatedResources,
        bool includeFuture, bool enabled, string? membershipToken, CancellationToken token)
    {
        if (!relatedResources)
        {
            if (includeFuture) throw Invalid("Future selection requires a verified collection.");
            if (identities is not IResourceAccessGraphReader reader || await reader.GetAccessGraphAsync(resource.Uid, token) is not { } graph
                || !graph.Documents.TryGetValue(resource.Uid, out var document) || !ResourceAccessGraph.Matches(resource, document.Identity)
                || graph.Describe(resource.Uid).Enabled is null) throw Invalid("The exact resource is not administratively activatable.");
            return await WriteAsync(resource, async ct =>
            {
                if (await states.GetAsync(resource, ct) is not null) return false;
                await states.PutAsync(resource, enabled, null, ct);
                return true;
            }, token);
        }
        var snapshot = await related.GetAsync(resource.Uid, token);
        if (membershipToken is not null && snapshot.MembershipToken != membershipToken)
            throw new ResourceConcurrencyException("The reviewed activation membership changed.");
        return await WriteAsync(resource, async ct =>
            {
                var previous = await rules.GetAsync(resource, ct);
                if (previous?.Rule.Enabled is not null) return false;
                await rules.PutAsync((previous?.Rule ?? new(resource)) with { Enabled = enabled,
                    ActivationMembers = includeFuture ? null : snapshot.Resources.Where(value => value.CanActivate).Select(value => value.Resource.Uid).ToArray() }, previous?.ETag, ct);
                return true;
            }, token);
    }

    public Task<bool> InitializeAccessAsync(ResourceAccessPolicy template, bool includeFuture, CancellationToken token) =>
        InitializeAccessAsync(template, includeFuture, null, token);

    public async Task<bool> InitializeAccessAsync(ResourceAccessPolicy template, bool includeFuture, string? membershipToken, CancellationToken token)
    {
        await policies.ValidateAsync(template, token);
        var snapshot = await related.GetAsync(template.Resource.Uid, token);
        if (membershipToken is not null && snapshot.MembershipToken != membershipToken)
            throw new ResourceConcurrencyException("The reviewed access membership changed.");
        return await WriteAsync(template.Resource, async ct =>
            {
                var previous = await rules.GetAsync(template.Resource, ct);
                if (previous?.Rule.Access is not null) return false;
                await rules.PutAsync((previous?.Rule ?? new(template.Resource)) with { Access = template,
                    AccessMembers = includeFuture ? null : snapshot.Resources.Where(value => !IsTechnical(value.Resource.Kind)).Select(value => value.Resource.Uid).ToArray() }, previous?.ETag, ct);
                return true;
            }, token);
    }

    private Task<bool> WriteAsync(ResourceAccessIdentity resource, Func<CancellationToken, Task<bool>> write, CancellationToken token) =>
        operations.WriteAsync(resource.Kind, resource.OwnerScopeRef, "resources/write", write, token);
    public static bool IsTechnical(string kind) => kind is "ExtensionBundleInstallation" or "ToolSetVersion" or "ToolDefinitionVersion"
        or "FlowVersion" or "AgentRevision" or "DataSourceProfileRevision";
    private static ResourceAccessPolicyException Invalid(string message) => new("collection_administration_invalid", message);
}
