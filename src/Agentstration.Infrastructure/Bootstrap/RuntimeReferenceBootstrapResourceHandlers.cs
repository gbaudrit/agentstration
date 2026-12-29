using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class RuntimeReferenceDefaultsBootstrapResourceHandler(
    IRuntimeReferencePolicies policies, RuntimeReferenceBootstrapInitialization initialization) : IBootstrapResourceHandler
{
    public string Kind => RuntimeReferenceBootstrapManifest.DefaultsKind;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        try
        {
            var defaults = RequireStartup(resource, operation);
            if (await initialization.IsSealedAsync(defaults, ct))
                return new(BootstrapResourceDisposition.Skip);
            var current = await policies.ReadAsync(ResourceScopeRef.Instance, ct);
            if (!defaults.Matches(current.Local))
            {
                EnsureInitialChoice(current.Local);
                _ = policies.Validate(current, defaults.Apply(current.Local));
            }
            return new(defaults.Matches(current.Local) ? BootstrapResourceDisposition.Skip : BootstrapResourceDisposition.Create);
        }
        catch (BootstrapReferenceException exception)
        {
            return new(BootstrapResourceDisposition.Invalid, [new(Kind, resource.Metadata.Name,
                BootstrapResourceDisposition.Invalid, exception.Message)]);
        }
        catch (ReferencePolicyException exception)
        {
            return new(BootstrapResourceDisposition.Invalid, [new(Kind, resource.Metadata.Name,
                BootstrapResourceDisposition.Invalid, BootstrapRuntimeReferenceCatalog.Translate(exception, owner: ResourceScopeRef.Instance).Message)]);
        }
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var defaults = RequireStartup(resource, operation);
        if (await initialization.IsSealedAsync(defaults, ct))
            return BootstrapResourceApplyResult.Skipped;
        var current = await policies.ReadAsync(ResourceScopeRef.Instance, ct);
        var changed = !defaults.Matches(current.Local);
        if (changed)
        {
            // An interrupted write of the same settings is harmless. A different existing Instance
            // choice must be preserved, even if the initialization attempt is still pending.
            EnsureInitialChoice(current.Local);
            try
            {
                await policies.WriteAsync(ResourceScopeRef.Instance, current.Revision, defaults.Apply(current.Local), ct);
            }
            catch (ReferencePolicyException exception)
            {
                throw BootstrapRuntimeReferenceCatalog.Translate(exception, owner: ResourceScopeRef.Instance);
            }
        }
        await initialization.SealAsync(defaults, ct);
        return changed ? BootstrapResourceApplyResult.Created : BootstrapResourceApplyResult.Skipped;
    }

    private static BuiltinsDefaults RequireStartup(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation)
    {
        if (!operation.FromStartup || operation.ProfileScope != BootstrapProfileScope.Instance || operation.Target is not null)
            throw new BootstrapReferenceException("bootstrap_reference_initial_only", owner: ResourceScopeRef.Instance);
        return RuntimeReferenceBootstrapManifest.Defaults(resource);
    }

    private static void EnsureInitialChoice(ReferencePolicyLayer local)
    {
        if (local.BuiltinsEnabled is not null || !local.BuiltinsDefaultEnabled)
            throw new BootstrapReferenceException("bootstrap_reference_conflict", owner: ResourceScopeRef.Instance);
    }
}

internal abstract class RuntimeReferenceBootstrapResourceHandler(
    string kind, BootstrapRuntimeReferenceCatalog catalog) : IBootstrapResourceHandler
{
    public string Kind => kind;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => Enum.IsDefined(profileScope);

    public Task<string?> GetValidationFingerprintAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct) => catalog.FingerprintAsync(operation, ct);

    public Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct) =>
        catalog.PlanAsync(resource, operation, planning, ct);

    public Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct) => catalog.ApplyAsync(resource, operation, ct);
}

internal sealed class RuntimeReferenceRuleBootstrapResourceHandler(BootstrapRuntimeReferenceCatalog catalog)
    : RuntimeReferenceBootstrapResourceHandler(RuntimeReferenceBootstrapManifest.RuleKind, catalog);

internal sealed class RuntimeReferencePolicyBootstrapResourceHandler(BootstrapRuntimeReferenceCatalog catalog)
    : RuntimeReferenceBootstrapResourceHandler(RuntimeReferenceBootstrapManifest.PolicyKind, catalog);

internal sealed class BootstrapRuntimeReferenceCatalog(
    IRuntimeReferencePolicies policies, IPlatformAuthorizationService authorization, IIdentityStore identities,
    RuntimeReferenceBootstrapInitialization initialization)
{
    internal async Task<string?> FingerprintAsync(BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var scope = await AuthorizeAsync(operation, ct);
        var snapshot = await policies.ReadAsync(scope, ct);
        return $"runtime-reference-policy/{scope.Value}/{snapshot.Revision}";
    }

    internal async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        try
        {
            var scope = await AuthorizeAsync(operation, ct);
            var current = await policies.ReadAsync(scope, ct);
            if (operation.FromStartup && scope == ResourceScopeRef.Instance)
            {
                foreach (var manifest in planning.Documents(RuntimeReferenceBootstrapManifest.DefaultsKind))
                {
                    var defaults = RuntimeReferenceBootstrapManifest.Defaults(manifest);
                    if (!await initialization.IsSealedAsync(defaults, ct))
                        current = policies.Validate(current, defaults.Apply(current.Local));
                }
            }
            var declaration = Declaration.Parse(resource);
            var prior = planning.Documents(RuntimeReferenceBootstrapManifest.RuleKind)
                .Concat(planning.Documents(RuntimeReferenceBootstrapManifest.PolicyKind))
                .Select(Declaration.Parse).ToArray();
            foreach (var previous in prior)
            {
                if (previous.Id == declaration.Id && previous.Kind == declaration.Kind && !previous.SameAs(declaration))
                    throw new BootstrapReferenceException("bootstrap_reference_duplicate", declaration.Id, scope);
                var staged = Add(previous, current);
                if (staged.Replacement is { } next) current = policies.Validate(current, next);
            }
            var change = Add(declaration, current);
            if (change.Replacement is { } nextLayer)
            {
                _ = policies.Validate(current, nextLayer);
                return new(BootstrapResourceDisposition.Create);
            }
            return change.Preserved ? new(BootstrapResourceDisposition.Skip,
                [new(resource.Kind, declaration.Id, BootstrapResourceDisposition.Skip, "bootstrap_reference_preserved")])
                : new(BootstrapResourceDisposition.Skip);
        }
        catch (ReferencePolicyException exception)
        {
            return Invalid(resource, Translate(exception, resource.Metadata.Name));
        }
        catch (BootstrapReferenceException exception)
        {
            return Invalid(resource, exception);
        }
    }

    internal async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        try
        {
            var scope = await AuthorizeAsync(operation, ct);
            var declaration = Declaration.Parse(resource);
            var current = await policies.ReadAsync(scope, ct);
            var change = Add(declaration, current);
            if (change.Replacement is not { } replacement) return BootstrapResourceApplyResult.Skipped;
            // Write obtains the same revision and enforces the full parent policy again.
            await AuthorizeAsync(operation, ct);
            await policies.WriteAsync(scope, current.Revision, replacement, ct);
            return BootstrapResourceApplyResult.Created;
        }
        catch (ReferencePolicyException exception)
        {
            throw Translate(exception, resource.Metadata.Name);
        }
    }

    private async Task<ResourceScopeRef> AuthorizeAsync(BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        if (!operation.FromStartup && (operation.ActorPrincipalId is not { } actor
                || !await authorization.IsPlatformAdministratorAsync(actor, ct)))
            throw new AuthorizationDeniedException("platform/admin");

        if (operation.ProfileScope == BootstrapProfileScope.Instance && operation.Target is null)
            return ResourceScopeRef.Instance;
        if (operation.Target?.TenantId is not { } tenantId
            || await identities.GetTenantAsync(tenantId, ct) is not { Status: TenantStatus.Active } tenant
            || OperationalTopologyIdentities.IsSystemTenant(tenant))
            throw new BootstrapReferenceException("bootstrap_reference_target_invalid");
        if (operation.ProfileScope == BootstrapProfileScope.Tenant && operation.Target.WorkspaceId is null)
            return ResourceScopeRef.Tenant(tenantId);
        if (operation.ProfileScope == BootstrapProfileScope.Workspace && operation.Target.WorkspaceId is { } workspaceId
            && await identities.GetWorkspaceAsync(tenantId, workspaceId, ct) is { Status: WorkspaceStatus.Active } workspace
            && !OperationalTopologyIdentities.IsOperationalWorkspace(workspace))
            return ResourceScopeRef.Workspace(workspaceId);
        throw new BootstrapReferenceException("bootstrap_reference_target_invalid");
    }

    private static Change Add(Declaration declaration, ReferencePolicySnapshot current)
    {
        var local = current.Local;
        var id = declaration.Id;
        if (declaration.Rule is { } rule)
        {
            var existing = local.Rules.SingleOrDefault(value => value.Id == id);
            if (existing is { Retired: true })
                throw new BootstrapReferenceException("bootstrap_reference_conflict", id, current.Scope);
            if (existing is not null)
                return new(null, existing != rule);
            return new(local with { Rules = [.. local.Rules, rule] });
        }

        var requested = declaration.Policy!;
        var prior = local.Policies.SingleOrDefault(value => value.RuleId == id);
        // Validate the requested intent even when create-only semantics would otherwise skip a local row.
        RequireCompatible(current, requested);
        if (prior is not null)
        {
            if (Opposite(prior.Enabled, requested.Enabled)
                || prior.Enabled == false && RequiresContext(requested)
                || requested.Enabled == false && RequiresContext(prior)
                || requested.Contexts?.Any(pair => prior.Contexts?.TryGetValue(pair.Key, out var value) == true && pair.Value != value) == true)
                throw new BootstrapReferenceException("bootstrap_reference_conflict", id, current.Scope);
            return new(null, !SamePolicy(prior, requested));
        }

        return requested.Enabled is null && requested.Contexts is not { Count: > 0 }
            ? new(null) : new(local with { Policies = [.. local.Policies, requested] });
    }

    private static void RequireCompatible(ReferencePolicySnapshot current, ReferenceRulePolicy requested)
    {
        var rule = current.Rules.SingleOrDefault(value => value.Rule.Id == requested.RuleId && !value.Rule.Retired)
            ?? throw new BootstrapReferenceException("bootstrap_reference_rule_unknown", requested.RuleId, current.Scope);
        if (rule.Activation.Locked && (Opposite(rule.Activation.Enabled, requested.Enabled)
            || !rule.Activation.Enabled && RequiresContext(requested)))
            throw new BootstrapReferenceException("bootstrap_reference_conflict", requested.RuleId, rule.Activation.Owner);
        foreach (var (origin, decision) in rule.Contexts)
            if (decision.Locked && (requested.Enabled == false && decision.Enabled
                || requested.Contexts?.TryGetValue(origin, out var wanted) == true && wanted != decision.Enabled))
                throw new BootstrapReferenceException("bootstrap_reference_conflict", requested.RuleId, decision.Owner);
    }

    private static bool Opposite(bool? first, bool? second) => first.HasValue && second.HasValue && first.Value != second.Value;
    private static bool RequiresContext(ReferenceRulePolicy policy) => policy.Contexts?.Values.Contains(true) == true;

    private static bool SamePolicy(ReferenceRulePolicy first, ReferenceRulePolicy second) =>
        first.Enabled == second.Enabled && (first.Contexts?.Count ?? 0) == (second.Contexts?.Count ?? 0)
        && first.Contexts?.Any(pair => second.Contexts?.TryGetValue(pair.Key, out var value) != true || pair.Value != value) != true;

    private static BootstrapResourcePlanResult Invalid(BootstrapResourceDocument resource, BootstrapReferenceException exception) =>
        new(BootstrapResourceDisposition.Invalid, [new(resource.Kind, resource.Metadata.Name,
            BootstrapResourceDisposition.Invalid, exception.Message)]);

    internal static BootstrapReferenceException Translate(ReferencePolicyException exception, string? name = null, ResourceScopeRef? owner = null)
    {
        var code = exception.Code switch
        {
            "revision_conflict" => "bootstrap_reference_revision_changed",
            "scope_unavailable" => "bootstrap_reference_target_invalid",
            "duplicate_id" or "immutable_id" => "bootstrap_reference_duplicate",
            "locked_policy" or "required_context" or "locked_order" => "bootstrap_reference_conflict",
            "invalid_rule_target" => "bootstrap_reference_rule_unknown",
            _ => "bootstrap_reference_policy_invalid"
        };
        return new(code, exception.RuleId ?? name, exception.Scope ?? owner);
    }

    private sealed record Change(ReferencePolicyLayer? Replacement, bool Preserved = false);

    private sealed record Declaration(string Kind, string Id, ReferenceRuleDefinition? Rule, ReferenceRulePolicy? Policy)
    {
        internal static Declaration Parse(BootstrapResourceDocument resource)
        {
            if (resource.Kind == RuntimeReferenceBootstrapManifest.RuleKind)
            {
                var rule = RuntimeReferenceBootstrapManifest.Rule(resource);
                return new(resource.Kind, rule.Id, rule, null);
            }
            var policy = RuntimeReferenceBootstrapManifest.Policy(resource);
            return new(resource.Kind, policy.RuleId, null, policy);
        }

        internal bool SameAs(Declaration other) =>
            Rule is not null ? Rule == other.Rule : SamePolicy(Policy!, other.Policy!);
    }
}
