using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Extensions.Aep;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class ResourceAccessPolicyBootstrapHandler(
    IResourceIdentityCatalog identities,
    IResourceAccessPolicyService policies,
    IResourceScopeResolver scopeResolver,
    ExtensionEnrollmentPolicyService targets,
    IRequestContextScopeFactory scopes,
    IResourceGovernanceContext governance, BootstrapAdministrationResources administrationResources,
    ResourceCollectionAdministrationService collections, ResourceRelatedAccessService related, IResourceCollectionRuleStore rules) : IBootstrapResourceHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public string Kind => "ResourceAccessPolicy";
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;
    public bool IsAdministration(BootstrapResourceDocument resource) => resource.Definition.ValueKind == JsonValueKind.Object
        && resource.Definition.TryGetProperty("resource", out var selector) && selector.ValueKind == JsonValueKind.Object
        && (resource.Definition.TryGetProperty("selection", out var selection) && selection.ValueKind != JsonValueKind.Null
            || selector.TryGetProperty("extensionRef", out var extension) && extension.ValueKind == JsonValueKind.Object
            || selector.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && kind.GetString() == "ExtensionRegistration");
    public async Task<string?> GetFingerprintAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation, CancellationToken token)
    {
        if (!IsAdministration(resource)) return null;
        RequireAdministrativeInput();
        // Fingerprint exact ownership before input resolution. Grants may still contain
        // configured value expressions; Plan/Apply validate their resolved definition.
        var selector = resource.Definition.GetProperty("resource").Deserialize<BootstrapAdministrationResourceSelector>(JsonOptions)
            ?? throw BootstrapAdministrationResources.Invalid("An administration resource selector is required.");
        var identity = await administrationResources.ResolveAsync(selector, BootstrapExtensionReferencePreparation.ConsumerScope(operation), token);
        var relatedSelection = resource.Definition.TryGetProperty("selection", out var selection) && selection.ValueKind != JsonValueKind.Null;
        return await administrationResources.FingerprintAsync(identity, relatedSelection, token);
    }

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken cancellationToken)
    {
        RequireAdministrativeInput();
        var definition = Read(resource);
        var owner = BootstrapExtensionReferencePreparation.ConsumerScope(operation);
        var identity = await FindAsync(definition.Resource, owner, cancellationToken);
        if (definition.Selection is not null)
        {
            if (identity is null) throw BootstrapAdministrationResources.Unavailable("The related policy target must be materialized first.");
            var template = await TemplateAsync(definition, identity, cancellationToken);
            await policies.ValidateAsync(template, cancellationToken);
            var snapshot = await related.GetAsync(identity.Uid, cancellationToken);
            var key = identity.Uid + ":related";
            if (planning.Contains(Kind, key)) throw BootstrapAdministrationResources.Invalid("Several access declarations select the same exact collection.");
            planning.Register(Kind, key);
            var disposition = (await rules.GetAsync(template.Resource, cancellationToken))?.Rule.Access is null
                ? BootstrapResourceDisposition.Create : BootstrapResourceDisposition.Skip;
            return new(disposition, snapshot.Resources.Where(value => !ResourceCollectionAdministrationService.IsTechnical(value.Resource.Kind))
                .Select(value => new BootstrapResourcePlanDetail(value.Resource.Kind, value.Name,
                    value.Policy is null ? disposition : BootstrapResourceDisposition.Skip, "bootstrap_feature_access_default")
                { Reference = new(value.Name, value.Resource.OwnerScopeRef, value.Resource.Namespace) }).ToArray());
        }
        if (identity is not null && await policies.GetAsync(identity.Uid, cancellationToken) is not null)
            return new(BootstrapResourceDisposition.Skip);
        var ns = definition.Resource.Namespace ?? ResourceNamespace.Default;
        if (identity is null && !WorkspaceBootstrapResource.IsAvailable(planning,
                definition.Resource.Kind ?? throw BootstrapAdministrationResources.Invalid("A kind is required."), definition.Resource.Name ?? throw BootstrapAdministrationResources.Invalid("A name is required."), ns))
            throw new DeclarativeBootstrapException($"Resource '{owner}/{ns}/{definition.Resource.Kind}/{definition.Resource.Name}' must exist or be planned before its access policy.");
        _ = await ResolveGrantsAsync(definition, owner, cancellationToken);
        if (owner.Kind == ResourceScopeKind.Workspace && definition.AllDescendantActions.Count > 0)
            throw BootstrapAdministrationResources.Invalid("A Workspace has no descendant scopes.");
        var selector = identity is not null ? identity.Uid + ":self" : $"{owner}/{ns}/{definition.Resource.Kind}/{definition.Resource.Name}";
        if (planning.Contains(Kind, selector))
            throw new DeclarativeBootstrapException($"Several access policies select '{selector}'.");
        planning.Register(Kind, selector);
        return new(BootstrapResourceDisposition.Create);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        RequireAdministrativeInput();
        var definition = Read(resource);
        var owner = BootstrapExtensionReferencePreparation.ConsumerScope(operation);
        var identity = await FindAsync(definition.Resource, owner, cancellationToken)
            ?? throw new DeclarativeBootstrapException($"Resource '{definition.Resource.Kind}/{definition.Resource.Name}' does not exist in '{owner}'.");
        var current = IsAdministration(resource) ? await administrationResources.ReviewAsync(
            ResourceAccessGraph.Identity(identity), definition.Selection is not null, cancellationToken) : null;
        if (operation.ReviewedFingerprint is { } reviewed && reviewed != current?.Fingerprint)
            throw new ResourceConcurrencyException("The reviewed access inventory changed.");
        if (definition.Selection is not null)
            return await collections.InitializeAccessAsync(await TemplateAsync(definition, identity, cancellationToken), definition.IncludeFuture, current?.Snapshot?.MembershipToken, cancellationToken)
                ? BootstrapResourceApplyResult.Created : BootstrapResourceApplyResult.Skipped;
        if (await policies.GetAsync(identity.Uid, cancellationToken) is not null)
            return BootstrapResourceApplyResult.Skipped;
        var grants = await ResolveGrantsAsync(definition, owner, cancellationToken);
        try
        {
            _ = await policies.PutAsync(new(new(identity.Uid, owner, identity.Namespace, identity.Kind,
                IsAdministration(resource) ? null : identity.Generation, IsAdministration(resource) ? null : identity.Version), grants) { AllDescendantActions = definition.AllDescendantActions }, null, cancellationToken);
        }
        catch (ResourceConcurrencyException)
        {
            if (await policies.GetAsync(identity.Uid, cancellationToken) is null) throw;
            return BootstrapResourceApplyResult.Skipped;
        }
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<ResourceIdentitySnapshot?> FindAsync(BootstrapAdministrationResourceSelector selector,
        ResourceScopeRef owner, CancellationToken cancellationToken)
    {
        if (selector.ExtensionRef is not null || selector.Kind == "ExtensionRegistration")
        {
            var resolved = await administrationResources.ResolveAsync(selector, owner, cancellationToken);
            return await identities.GetIdentityByUidAsync(resolved.Uid, cancellationToken);
        }
        var inventory = await identities.ListExactInventoryAsync(owner, cancellationToken);
        var entry = inventory.SingleOrDefault(value => value.Kind == selector.Kind && value.Name == selector.Name
            && value.Namespace == (selector.Namespace ?? ResourceNamespace.Default));
        return entry is null ? null : await identities.GetIdentityByUidAsync(entry.Uid, cancellationToken);
    }

    private async Task<IReadOnlyList<ResourceAccessGrant>> ResolveGrantsAsync(PolicyDefinition definition,
        ResourceScopeRef owner, CancellationToken cancellationToken)
    {
        var result = new List<ResourceAccessGrant>();
        foreach (var grant in definition.Grants)
        {
            ResourceScopeRef target;
            // Name/ID resolution is administrative and read-only; policy writes
            // below still use the original owner context and existing authorization.
            using (scopes.PushSystem())
                target = (await targets.ResolveLevelAsync(grant.TargetLevel, "bootstrap-access-policy", cancellationToken)).ScopeRef;
            var resolved = await scopeResolver.ResolveAsync(target, cancellationToken)
                ?? throw new DeclarativeBootstrapException($"Access policy target '{grant.TargetLevel}' does not exist.");
            if (!resolved.Ancestors.Any(value => value.Ref == owner))
                throw new DeclarativeBootstrapException($"Access policy target '{grant.TargetLevel}' must be a descendant of '{owner}'.");
            if (result.Any(value => value.TargetScopeRef == target))
                throw new DeclarativeBootstrapException($"Duplicate access policy target '{grant.TargetLevel}'.");
            result.Add(new(target, grant.Actions, grant.IncludeDescendants) { DeniedActions = grant.DeniedActions });
        }
        return result;
    }

    private void RequireAdministrativeInput()
    {
        if (governance.Current is { } authority
            && (authority.IsManaged || authority.Origin.Kind != ResourceOriginKind.User))
            throw new DeclarativeBootstrapException("Access policies require local administrative Bootstrap input; managed bundles cannot declare them.");
    }

    private static PolicyDefinition Read(BootstrapResourceDocument resource)
    {
        var definition = resource.Definition.Deserialize<PolicyDefinition>(JsonOptions)
            ?? throw new DeclarativeBootstrapException("An access policy definition is required.");
        if (definition.Resource is null || definition.Resource.ExtensionRef is null && (string.IsNullOrWhiteSpace(definition.Resource.Kind) || string.IsNullOrWhiteSpace(definition.Resource.Name)))
            throw new DeclarativeBootstrapException("An access policy requires a resource kind and name.");
        if (definition.Grants is null || definition.Grants.Count > 256 || definition.Grants.Any(grant =>
                grant is null || string.IsNullOrWhiteSpace(grant.TargetLevel) || grant.Actions is null || grant.DeniedActions is null || grant.Actions.Count + grant.DeniedActions.Count == 0
                || grant.Actions.Concat(grant.DeniedActions).Any(action => !Enum.IsDefined(action))
                || grant.Actions.Intersect(grant.DeniedActions).Any()
                || grant.Actions.Distinct().Count() != grant.Actions.Count || grant.DeniedActions.Distinct().Count() != grant.DeniedActions.Count))
            throw new DeclarativeBootstrapException("Access policies require bounded grants with unique discover/use actions and explicit targets.");
        if (definition.AllDescendantActions is null || definition.AllDescendantActions.Any(action => !Enum.IsDefined(action))
            || definition.AllDescendantActions.Distinct().Count() != definition.AllDescendantActions.Count
            || definition.Selection is { Related: not "all" } || definition.IncludeFuture && definition.Selection is null)
            throw BootstrapAdministrationResources.Invalid("Access requires unique descendant actions and either self selection or related: all.");
        return definition;
    }

    private async Task<ResourceAccessPolicy> TemplateAsync(PolicyDefinition definition, ResourceIdentitySnapshot identity, CancellationToken token) =>
        new(ResourceAccessGraph.Identity(identity), await ResolveGrantsAsync(definition, identity.ScopeRef, token))
        { AllDescendantActions = definition.AllDescendantActions };

    private sealed record PolicyDefinition(BootstrapAdministrationResourceSelector Resource)
    {
        public IReadOnlyList<PolicyGrant> Grants { get; init; } = [];
        public IReadOnlyList<ResourceAccessAction> AllDescendantActions { get; init; } = [];
        public BootstrapRelatedSelection? Selection { get; init; }
        public bool IncludeFuture { get; init; }
    }
    private sealed record PolicyGrant(string TargetLevel)
    {
        public IReadOnlyList<ResourceAccessAction> Actions { get; init; } = [];
        public IReadOnlyList<ResourceAccessAction> DeniedActions { get; init; } = [];
        public bool IncludeDescendants { get; init; }
    }
}
