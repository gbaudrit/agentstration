using System.Security.Cryptography;
using System.Text;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement;

public sealed partial class ResourceRelatedAccessService(IResourceIdentityCatalog identities,
    IResourceAccessPolicyService policies, IResourceScopeResolver scopes, IResourceScopeOperations operations,
    IResourceOperationalStateStore states, IResourceCollectionRuleStore? collectionRules = null,
    IResourceAccessAdministrationStore? administration = null,
    Agentstration.Security.Contracts.ISecurityAuditWriter? audit = null)
{
    private const int MaximumMembers = 1000;
    private static readonly ResourceAccessAction[] Actions = [ResourceAccessAction.Discover, ResourceAccessAction.Use];

    public async Task<ResourceRelatedAccessSnapshot> GetAsync(Guid parentUid, CancellationToken cancellationToken)
    {
        var (graph, parent, members) = await ReadAsync(parentUid, cancellationToken);
        var snapshot = Snapshot(graph, parent, members);
        var grouped = graph.Describe(parentUid).Groups.Where(uid => graph.Documents.ContainsKey(uid)
            && graph.Documents[uid].Identity.ScopeRef == parent.Identity.ScopeRef && graph.Describe(uid).Valid).ToArray();
        // ReadAsync already requires exact owner administration, including the non-interactive Bootstrap actor.
        return snapshot with { Defaults = collectionRules is null ? null : await collectionRules.GetAsync(snapshot.Parent, cancellationToken), CanManage = true,
            Groups = grouped.Length == 0 ? [] : Snapshot(graph, parent, grouped).Resources.Select(item => item with
            { MemberUids = graph.Describe(item.Resource.Uid).Members.Intersect(members).ToArray() }).ToArray() };
    }

    public async Task<ResourceRelatedAccessEvaluation> EvaluateAsync(Guid parentUid, ResourceScopeRef consumer,
        CancellationToken cancellationToken)
    {
        var (graph, parent, members) = await ReadAsync(parentUid, cancellationToken);
        return (await EvaluateScopeAsync(graph, parent, members, consumer, cancellationToken)).Evaluation;
    }

    public async Task<ResourceRelatedAccessPreview> PreviewAsync(Guid parentUid,
        ResourceRelatedAccessPreviewRequest request, CancellationToken cancellationToken)
    {
        var (graph, parent, members, _, results, _) = await PrepareDraftAsync(parentUid, request, cancellationToken);
        var evaluated = new List<ResourceRelatedAccessScopePreview>();
        foreach (var consumer in request.ConsumerScopes.Distinct())
            evaluated.Add(await EvaluateScopeAsync(graph, parent, members, consumer, cancellationToken));
        return new(evaluated, results);
    }

    private async Task<ResourceRelatedAccessScopePreview> EvaluateScopeAsync(ResourceAccessGraph graph,
        ResourceAccessDocument parent, IReadOnlyList<Guid> members, ResourceScopeRef consumer, CancellationToken token)
    {
        var resolved = await scopes.ResolveAsync(consumer, token);
        if (resolved is null || consumer == parent.Identity.ScopeRef
            || !resolved.Ancestors.Any(value => value.Ref == parent.Identity.ScopeRef))
            return new(consumer, new(false, 0, 0, members.Count, 0, [ResourceAccessDecisionReasons.ConsumerOutsideOwnerTree]), []);
        var ancestors = resolved.Ancestors.Select(value => value.Ref).ToArray();
        var eligible = Actions.All(action => graph.Evaluate(ResourceAccessGraph.Identity(parent.Identity), consumer, ancestors, action).Allowed);
        var resources = members.Select(uid =>
        {
            var document = graph.Documents[uid];
            var identity = ResourceAccessGraph.Identity(document.Identity);
            var discover = graph.Evaluate(identity, consumer, ancestors, ResourceAccessAction.Discover);
            var use = graph.Evaluate(identity, consumer, ancestors, ResourceAccessAction.Use);
            var direct = document.Policy?.Grants.SingleOrDefault(value => value.TargetScopeRef == consumer);
            ResourceRelatedAccessMode? mode = direct?.DeniedActions.Contains(ResourceAccessAction.Use) == true
                ? ResourceRelatedAccessMode.Deny : direct?.Actions.Contains(ResourceAccessAction.Use) == true
                    ? ResourceRelatedAccessMode.Allow : null;
            var relations = graph.Describe(uid);
            return new ResourceRelatedAccessResourceEvaluation(uid, discover.Allowed, use.Allowed, use.ReasonCode, mode,
                relations.Enabled == false, relations.Available == false) { HasExplicitRule = direct is not null };
        }).ToArray();
        var evaluation = new ResourceRelatedAccessEvaluation(eligible, resources.Count(value => value.Discoverable),
            resources.Count(value => value.Authorized), members.Count, resources.Count(value => value.HasExplicitRule),
            resources.Where(value => !value.Authorized).Select(value => value.ReasonCode).Distinct().ToArray())
            { Unavailable = resources.Count(value => value.Disabled || value.Unavailable) };
        bool HasRules(ResourceAccessPolicy? policy) => policy is not null &&
            (policy.AllDescendantActions.Count > 0 || policy.Grants.Any(grant =>
                (grant.TargetScopeRef == consumer || grant.IncludeDescendants && ancestors.Contains(grant.TargetScopeRef))
                && (grant.Actions.Count > 0 || grant.DeniedActions.Count > 0)));
        var defaults = graph.Documents[parent.Identity.Uid].CollectionRule;
        var configured = members.Any(uid => HasRules(graph.Documents[uid].Policy))
            || defaults is not null && HasRules(defaults.Access)
                && members.Any(uid => defaults.AccessMembers is null || defaults.AccessMembers.Contains(uid));
        return new(consumer, evaluation, resources) { HasConfiguredAccess = configured };
    }

    public async Task<IReadOnlyList<ResourceRelatedAccessResult>> ApplyAsync(Guid parentUid,
        ResourceRelatedAccessRequest request, CancellationToken cancellationToken)
    {
        var (graph, parent, members) = await ReadAsync(parentUid, cancellationToken);
        if (request.MembershipToken != Token(graph, parent, members))
            throw new ResourceConcurrencyException("The related resource membership changed. Review the current inventory.");
        var targets = await ValidateAsync(graph, parent, members, request, cancellationToken);
        return await operations.WriteAsync(parent.Identity.Kind, parent.Identity.ScopeRef, "resources/write", async token =>
        {
            var results = new List<ResourceRelatedAccessResult>();
            foreach (var uid in targets)
            {
                token.ThrowIfCancellationRequested();
                var member = graph.Documents[uid];
                var current = await policies.GetAsync(uid, token);
                if (!request.PolicyETags.TryGetValue(uid, out var expected) || expected != current?.ETag)
                {
                    results.Add(new(uid, false, "policy_conflict"));
                    continue;
                }
                var policy = current?.Policy ?? new(ResourceAccessGraph.Identity(member.Identity), []);
                var command = MemberCommand(graph, uid, targets, request, policy, parentUid);
                if (command is null) continue;
                var updated = ChangePolicy(policy, command, parentUid);
                if (updated is null)
                {
                    results.Add(new(uid, false, "explicit_deny_preserved"));
                    continue;
                }
                try
                {
                    if (command.Mode == ResourceRelatedAccessMode.Inherit && updated.Grants.Count == 0 && updated.AllDescendantActions.Count == 0)
                    {
                        if (current is not null) await policies.DeleteAsync(uid, expected, token);
                    }
                    else await policies.PutAsync(updated, expected, token);
                    results.Add(new(uid, true, null));
                }
                catch (ResourceConcurrencyException) { results.Add(new(uid, false, "policy_conflict")); }
                catch (ResourceAccessPolicyException exception) { results.Add(new(uid, false, exception.Code)); }
            }
            return (IReadOnlyList<ResourceRelatedAccessResult>)results;
        }, cancellationToken);
    }

    private async Task<Guid[]> ValidateAsync(ResourceAccessGraph graph, ResourceAccessDocument parent,
        IReadOnlyList<Guid> members, ResourceRelatedAccessRequest request, CancellationToken token, bool requireEligible = true)
    {
        if (request.PolicyETags is null) throw Invalid("related_access_invalid", "Reviewed policy ETags are required.");
        if (!Enum.IsDefined(request.Mode)) throw Invalid("related_access_mode_invalid", "An access mode is required.");
        var targets = request.ResourceUids?.Distinct().ToArray() ?? members.ToArray();
        if (targets.Length > MaximumMembers || targets.Any(uid => !members.Contains(uid))
            || request.Individual && targets.Length != 1)
            throw Invalid("related_access_members_invalid", "Selected resources must belong to the exact saved collection.");
        var resolved = await scopes.ResolveAsync(request.ConsumerScopeRef, token);
        if (resolved is null || request.ConsumerScopeRef == parent.Identity.ScopeRef
            || !resolved.Ancestors.Any(value => value.Ref == parent.Identity.ScopeRef))
            throw Invalid("grant_target_outside_owner_tree", "The target must be an exact descendant scope.");
        if (requireEligible && request.Mode == ResourceRelatedAccessMode.Allow)
        {
            var ancestors = resolved.Ancestors.Select(value => value.Ref).ToArray();
            if (Actions.Any(action => !graph.Evaluate(ResourceAccessGraph.Identity(parent.Identity),
                request.ConsumerScopeRef, ancestors, action).Allowed))
                throw Invalid("parent_access_denied", "The parent does not permit this consumer scope/action.");
        }
        return targets;
    }

    private static ResourceRelatedAccessRequest? MemberCommand(ResourceAccessGraph graph, Guid uid,
        IReadOnlyList<Guid> targets, ResourceRelatedAccessRequest request, ResourceAccessPolicy policy, Guid parentUid)
    {
        var relationships = graph.Describe(uid);
        if (relationships.PolicySourceUid is { } source && targets.Contains(source)) return null;
        if (!request.Individual && request.Mode == ResourceRelatedAccessMode.Inherit
            && !policy.Grants.Any(grant => grant.TargetScopeRef == request.ConsumerScopeRef && grant.SourceResourceUid == parentUid))
            return null;
        if (!request.Individual && request.Mode == ResourceRelatedAccessMode.Allow && relationships.InheritFrom.Any(targets.Contains))
        {
            // Positive ToolSet grants remain inherited. Clear only a refusal authored by this collection.
            return policy.Grants.Any(grant => grant.TargetScopeRef == request.ConsumerScopeRef && grant.SourceResourceUid == parentUid)
                ? request with { Mode = ResourceRelatedAccessMode.Inherit } : null;
        }
        // A bulk refusal must also cover members that could use a different collection allowance.
        return request;
    }

    private static ResourceAccessPolicy? ChangePolicy(ResourceAccessPolicy policy,
        ResourceRelatedAccessRequest request, Guid parentUid)
    {
        var direct = policy.Grants.SingleOrDefault(value => value.TargetScopeRef == request.ConsumerScopeRef);
        if (!request.Individual && request.Mode != ResourceRelatedAccessMode.Inherit
            && direct?.DeniedActions.Count > 0 && direct.SourceResourceUid != parentUid) return null;
        var grants = policy.Grants.Where(value => value.TargetScopeRef != request.ConsumerScopeRef).ToList();
        if (request.Mode == ResourceRelatedAccessMode.Inherit)
        {
            if (!request.Individual && direct is not null && direct.SourceResourceUid != parentUid) grants.Add(direct);
        }
        else grants.Add(new(request.ConsumerScopeRef, request.Mode == ResourceRelatedAccessMode.Allow ? Actions : [],
            request.ConsumerScopeRef.Kind == ResourceScopeKind.Tenant)
        {
            DeniedActions = request.Mode == ResourceRelatedAccessMode.Deny ? Actions : [],
            SourceResourceUid = request.Individual ? null : parentUid
        });
        return policy with { Grants = grants.ToArray() };
    }

    public async Task<IReadOnlyList<ResourceRelatedAccessResult>> SetActivationAsync(Guid parentUid,
        ResourceRelatedActivationRequest request, CancellationToken token)
    {
        if (request.ResourceUids is null || request.OperationalETags is null)
            throw Invalid("related_activation_invalid", "Reviewed members and operational ETags are required.");
        var (graph, parent, members) = await ReadAsync(parentUid, token);
        if (request.MembershipToken != Token(graph, parent, members))
            throw new ResourceConcurrencyException("The collection membership changed.");
        var targets = request.ResourceUids.Distinct().ToArray();
        if (targets.Length > MaximumMembers || targets.Any(uid => !members.Contains(uid) || graph.Describe(uid).Enabled is null))
            throw Invalid("related_activation_invalid", "Every selected resource must be an activatable member of the exact collection.");
        return await operations.WriteAsync(parent.Identity.Kind, parent.Identity.ScopeRef, "resources/write", async ct =>
        {
            var results = new List<ResourceRelatedAccessResult>();
            foreach (var uid in targets)
            {
                ct.ThrowIfCancellationRequested();
                var identity = ResourceAccessGraph.Identity(graph.Documents[uid].Identity);
                var current = await states.GetAsync(identity, ct);
                if (!request.OperationalETags.TryGetValue(uid, out var expected) || expected != current?.ETag)
                { results.Add(new(uid, false, "operational_state_conflict")); continue; }
                try { await states.PutAsync(identity, request.Enabled, expected, ct); results.Add(new(uid, true, null)); }
                catch (ResourceConcurrencyException) { results.Add(new(uid, false, "operational_state_conflict")); }
            }
            return (IReadOnlyList<ResourceRelatedAccessResult>)results;
        }, token);
    }

    private async Task<(ResourceAccessGraph Graph, ResourceAccessDocument Parent, IReadOnlyList<Guid> Members)> ReadAsync(
        Guid uid, CancellationToken cancellationToken)
    {
        if (identities is not IResourceAccessGraphReader reader
            || await reader.GetAccessGraphAsync(uid, cancellationToken) is not { } graph
            || !graph.Documents.TryGetValue(uid, out var parent))
            throw Invalid("resource_not_found", "The exact parent resource was not found.");
        // Collection inventories are administrative projections, not a way to enumerate hidden child resources.
        await operations.WriteAsync(parent.Identity.Kind, parent.Identity.ScopeRef, "resources/write",
            _ => Task.FromResult(true), cancellationToken);
        var relationships = graph.Describe(uid);
        if (!relationships.Valid || !relationships.Collection || relationships.Groups.Any(group => !graph.Documents.ContainsKey(group)
            || graph.Documents[group].Identity.ScopeRef != parent.Identity.ScopeRef || !graph.Describe(group).Valid))
            throw Invalid("related_resources_unavailable", "This resource has no verified related collection.");
        if (relationships.Members.Count > MaximumMembers)
            throw Invalid("related_resources_limit", "The related collection exceeds its bounded limit.");
        return (graph, parent, relationships.Members);
    }

    private static ResourceRelatedAccessSnapshot Snapshot(ResourceAccessGraph graph, ResourceAccessDocument parent,
        IReadOnlyList<Guid> members) => new(ResourceAccessGraph.Identity(parent.Identity), Token(graph, parent, members),
        members.Select(uid =>
        {
            var value = graph.Documents[uid];
            var relationships = graph.Describe(uid);
            return new ResourceRelatedAccessItem(ResourceAccessGraph.Identity(value.Identity), value.Identity.Name,
                value.Policy is null ? null : new(value.Policy, value.PolicyETag!, value.PolicyUpdatedAt))
            {
                DisplayName = DisplayName(value), MemberUids = relationships.Valid ? relationships.Members.Intersect(members).ToArray() : [],
                InheritFrom = relationships.Valid ? relationships.InheritFrom.Intersect(members).ToArray() : [],
                CanActivate = relationships.Valid && relationships.Enabled is not null, Enabled = relationships.Enabled,
                Available = relationships.Available, OperationalETag = value.OperationalETag
            };
        }).ToArray());

    private static string? DisplayName(ResourceAccessDocument document)
    {
        var payload = document.Payload;
        if (payload.TryGetProperty("displayName", out var name) && name.ValueKind == System.Text.Json.JsonValueKind.String) return name.GetString();
        return payload.TryGetProperty("definition", out var definition) && definition.ValueKind == System.Text.Json.JsonValueKind.Object
            && definition.TryGetProperty("displayName", out name) && name.ValueKind == System.Text.Json.JsonValueKind.String ? name.GetString() : null;
    }

    private static string Token(ResourceAccessGraph graph, ResourceAccessDocument parent, IReadOnlyList<Guid> members) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{parent.Identity.Uid}:{parent.Identity.Generation}:{parent.Identity.ETag}:" +
            string.Join(";", graph.Describe(parent.Identity.Uid).Groups.Order().Select(uid => $"{uid}:{graph.Documents[uid].Identity.Generation}:{graph.Documents[uid].Identity.ETag}:{string.Join(",", graph.Describe(uid).Members.Order())}")) + ":" + string.Join(";",
            members.Order().Select(uid => $"{uid}:{graph.Documents[uid].Identity.Generation}:{graph.Documents[uid].Identity.ETag}")))));
    private static ResourceAccessPolicyException Invalid(string code, string message) => new(code, message);
}
