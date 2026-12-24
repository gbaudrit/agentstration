using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;

namespace Agentstration.ResourceManagement;

public sealed partial class ResourceRelatedAccessService
{
    public async Task<ResourceRelatedAccessSnapshot> SaveDraftAsync(Guid parentUid,
        ResourceRelatedAccessPreviewRequest request, CancellationToken token)
    {
        if (administration is null || collectionRules is null)
            throw new InvalidOperationException("Atomic access administration is not configured.");
        var (graph, parent, members, proposed, _, defaults) = await PrepareDraftAsync(parentUid, request, token);
        if (parent.PolicyETag != request.ParentPolicyETag)
            throw new ResourceConcurrencyException("The parent access policy changed.");
        var savedDefaults = await collectionRules.GetAsync(ResourceAccessGraph.Identity(parent.Identity), token);
        if (savedDefaults?.ETag != request.DefaultsETag)
            throw new ResourceConcurrencyException("The collection defaults changed.");
        foreach (var change in request.Changes)
            await ValidateAsync(graph, parent, members, new(change.ConsumerScopeRef, change.Mode,
                request.MembershipToken, request.PolicyETags) { ResourceUids = change.ResourceUids, Individual = change.Individual }, token);
        foreach (var policy in proposed.Values) await policies.ValidateAsync(policy, token);
        var expected = members.Append(parentUid).Distinct().Select(uid =>
            new ResourceAccessPolicyVersion(ResourceAccessGraph.Identity(graph.Documents[uid].Identity),
                uid == parentUid ? request.ParentPolicyETag : request.PolicyETags[uid])).ToArray();
        var restored = proposed.Values.Where(policy => policy.Resource.Uid != parentUid
            && policy.Grants.Count == 0 && policy.AllDescendantActions.Count == 0).Select(policy => policy.Resource).ToArray();
        var writes = proposed.Values.Where(policy => !restored.Any(identity => identity.Uid == policy.Resource.Uid)).ToArray();
        await operations.WriteAsync(parent.Identity.Kind, parent.Identity.ScopeRef, "resources/write", async ct =>
        {
            await administration.CommitAsync(new(expected, writes,
                ResourceAccessGraph.Identity(parent.Identity), defaults, request.DefaultsETag) { DeletePolicies = restored }, ct);
            return true;
        }, token);
        if (audit is not null)
        {
            await audit.WriteAsync(new(SecurityAuditActions.ResourceAccessPolicySet,
                TenantId: parent.Identity.ScopeRef.Kind == ResourceScopeKind.Tenant ? parent.Identity.ScopeRef.TargetId : null,
                WorkspaceId: parent.Identity.ScopeRef.Kind == ResourceScopeKind.Workspace ? parent.Identity.ScopeRef.TargetId : null), token);
            if (defaults is not null) await audit.WriteAsync(new(SecurityAuditActions.ResourceCollectionDefaultsSet,
                TenantId: parent.Identity.ScopeRef.Kind == ResourceScopeKind.Tenant ? parent.Identity.ScopeRef.TargetId : null,
                WorkspaceId: parent.Identity.ScopeRef.Kind == ResourceScopeKind.Workspace ? parent.Identity.ScopeRef.TargetId : null), token);
        }
        return await GetAsync(parentUid, token);
    }

    private async Task<(ResourceAccessGraph Graph, ResourceAccessDocument Parent, IReadOnlyList<Guid> Members,
        Dictionary<Guid, ResourceAccessPolicy> Proposed, List<ResourceRelatedAccessResult> Results,
        ResourceCollectionRule? Defaults)> PrepareDraftAsync(Guid parentUid, ResourceRelatedAccessPreviewRequest request, CancellationToken token)
    {
        if (request.Changes is null || request.ConsumerScopes is null || request.PolicyETags is null
            || request.Changes.Count > 2000 || request.ConsumerScopes.Count > 256 || request.Changes.Any(change => change is null))
            throw Invalid("related_access_limit", "The preview exceeds its bounded limit.");
        var (graph, parent, members) = await ReadAsync(parentUid, token);
        if (request.MembershipToken != Token(graph, parent, members))
            throw new ResourceConcurrencyException("The related resource membership changed.");
        foreach (var uid in members)
            if (!request.PolicyETags.TryGetValue(uid, out var expected) || expected != graph.Documents[uid].PolicyETag)
                throw new ResourceConcurrencyException("An access policy changed. Review the current policies.");
        var proposed = new Dictionary<Guid, ResourceAccessPolicy>();
        ResourceCollectionRule? defaults = null;
        if (request.ParentPolicy is { } parentPolicy)
        {
            if (parentPolicy.Resource is null || parentPolicy.Resource.Uid != parentUid || !ResourceAccessGraph.Matches(parentPolicy.Resource, parent.Identity))
                throw Invalid("resource_uid_mismatch", "The proposed policy must address the exact parent.");
            if (request.ParentPolicyETag != parent.PolicyETag)
                throw new ResourceConcurrencyException("The parent access policy changed.");
            await policies.ValidateAsync(parentPolicy, token);
            proposed[parentUid] = parentPolicy with { Resource = ResourceAccessGraph.Identity(parent.Identity) };
            graph = graph.WithPolicies(proposed);
        }
        if (request.GrantParentAccessToMembers)
        {
            if (request.ParentPolicy is null || collectionRules is null)
                throw Invalid("related_access_draft_invalid", "A proposed parent policy is required for a grouped grant.");
            var previous = await collectionRules.GetAsync(ResourceAccessGraph.Identity(parent.Identity), token);
            if (previous?.ETag != request.DefaultsETag)
                throw new ResourceConcurrencyException("The collection defaults changed.");
            var identity = ResourceAccessGraph.Identity(parent.Identity);
            if (request.ParentPolicy.AllDescendantActions.Count > 0 || request.ParentPolicy.Grants.Any(grant => grant.Actions.Count > 0))
                defaults = (previous?.Rule ?? new(identity)) with
            {
                Access = (previous?.Rule.Access ?? new(identity, [])) with { AllDescendantActions = Actions },
                AccessMembers = previous?.Rule is { Access: not null, AccessMembers: null } ? null
                    : members.Where(uid => !ResourceCollectionAdministrationService.IsTechnical(graph.Documents[uid].Identity.Kind)).ToArray()
            };
            if (defaults is not null) graph = graph.WithCollectionRule(defaults);
        }
        var results = new List<ResourceRelatedAccessResult>();
        foreach (var change in request.Changes)
        {
            var command = new ResourceRelatedAccessRequest(change.ConsumerScopeRef, change.Mode,
                request.MembershipToken, request.PolicyETags) { ResourceUids = change.ResourceUids, Individual = change.Individual };
            var targets = await ValidateAsync(graph, parent, members, command, token, false);
            foreach (var uid in targets)
            {
                var policy = proposed.GetValueOrDefault(uid) ?? graph.Documents[uid].Policy
                    ?? new(ResourceAccessGraph.Identity(graph.Documents[uid].Identity), []);
                var memberCommand = MemberCommand(graph, uid, targets, command, policy, parentUid);
                if (memberCommand is null) continue;
                var updated = ChangePolicy(policy, memberCommand, parentUid);
                if (updated is null) results.Add(new(uid, false, "explicit_deny_preserved"));
                else { proposed[uid] = updated; results.Add(new(uid, true, null)); }
            }
        }
        return (graph.WithPolicies(proposed), parent, members, proposed, results, defaults);
    }
}
