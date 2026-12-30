using System.Security.Cryptography;
using System.Text;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapApplicationResource> StartDeclarativeAsync(ApplyBootstrapProfilesRequest request,
        Guid actor, CancellationToken cancellationToken)
    {
        if (request.RequestId is not { } requestId || requestId == Guid.Empty || string.IsNullOrWhiteSpace(request.ExpectedDigest)
            || request.Composition is null || request.DeclarativePlanOptions is null)
            throw new DeclarativeBootstrapException("bootstrap_declarative_approval_required");
        var owner = (request.Composition.Scope, request.DeclarativePlanOptions.PlannedWorkspace, request.Target) switch
        {
            (BootstrapProfileScope.Workspace, { TenantId: var tenant }, null) when tenant != Guid.Empty => ResourceScopeRef.Tenant(tenant),
            (BootstrapProfileScope.Workspace, null, { TenantId: not null, WorkspaceId: { } workspace }) => ResourceScopeRef.Workspace(workspace),
            (BootstrapProfileScope.Tenant, null, { TenantId: { } tenant, WorkspaceId: null }) => ResourceScopeRef.Tenant(tenant),
            (BootstrapProfileScope.Instance, null, null) => ResourceScopeRef.Instance,
            _ => throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid")
        };
        var applicationId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{owner.Value}/{requestId:N}")).AsSpan(0, 16));
        var name = applicationId.ToString("N");
        if (await FindDeclarativeApplicationAsync(owner, name, request.ExpectedDigest, actor, cancellationToken) is { } prior)
            return prior;

        var selection = new BootstrapProfileSelection(request.Profiles ?? [], request.Target, request.Bindings,
            request.Source, request.Applications, request.Inputs)
        {
            Composition = request.Composition,
            Variant = request.Variant,
            DeclarativePlanOptions = request.DeclarativePlanOptions
        };
        BootstrapInputSelectionValidation.Validate(selection.Inputs);
        var preview = await PreviewAsync(selection, actor, cancellationToken);
        var plan = preview.DeclarativePlan ?? throw new DeclarativeBootstrapException("bootstrap_declarative_approval_required");
        var approved = BootstrapDeclarativeJournal.Approve(applicationId, plan, request.ExpectedDigest, actor);
        var approvedOwner = plan.Target.ExistingScope ?? (plan.Target.PlannedWorkspace is { } planned
            ? ResourceScopeRef.Tenant(planned.TenantId) : throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid"));
        if (owner != approvedOwner) throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid");
        var started = timeProvider.GetUtcNow();
        await applicationLock.Admission.WaitAsync(cancellationToken);
        try
        {
            if (await FindDeclarativeApplicationAsync(owner, name, request.ExpectedDigest, actor, cancellationToken) is { } duplicate)
                return duplicate;
            using var system = scopes.PushSystem();
            var applications = await store.ListAllAsync<BootstrapApplicationResource>(BootstrapKinds.BootstrapApplication, cancellationToken);
            if (applications.Count(application => application.Value.Definition.Status == BootstrapApplicationStatus.Running) >= 16)
                throw new DeclarativeBootstrapException("bootstrap_application_queue_full");
            var resource = new BootstrapApplicationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = BootstrapKinds.BootstrapApplication,
                Metadata = new() { Name = name },
                ScopeRef = owner,
                Generation = 1,
                Status = new() { ProvisioningState = ProvisioningState.Accepted },
                Definition = new()
                {
                    Source = BootstrapApplicationSource.Manual,
                    ActorPrincipalId = actor,
                    Profiles = preview.Profiles.Select(profile => profile.Name).ToArray(),
                    Scope = preview.Scope,
                    Target = preview.Target,
                    Digest = plan.Fingerprint,
                    StartedAt = started,
                    TotalResources = plan.Actions.Count,
                    ResourcePlan = ResourcePlan(preview),
                    Selection = selection with { DeclarativePlanOptions = selection.DeclarativePlanOptions! with { PlannedWorkspace = plan.Target.PlannedWorkspace } },
                    RequestIds = [requestId],
                    RequestFingerprint = plan.Fingerprint,
                    DeclarativeExecution = approved
                }
            };
            try { return (await store.PutExactAsync(owner, resource, null, true, cancellationToken)).Value; }
            catch (ResourceConcurrencyException)
            {
                if (await FindDeclarativeApplicationAsync(owner, name, request.ExpectedDigest, actor, cancellationToken) is { } concurrent)
                    return concurrent;
                throw;
            }
        }
        finally { applicationLock.Admission.Release(); }
    }

    private async Task<BootstrapApplicationResource?> FindDeclarativeApplicationAsync(ResourceScopeRef owner, string name, string expectedFingerprint, Guid actor,
        CancellationToken cancellationToken)
    {
        using var system = scopes.PushSystem();
        var existing = (await store.GetExactAsync<BootstrapApplicationResource>(new(owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, name), cancellationToken))?.Value;
        if (existing is null) return null;
        if (existing.Definition.ActorPrincipalId != actor || existing.Definition.DeclarativeExecution is not { } recorded
            || !string.Equals(recorded.ApprovedPlan.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
            throw new DeclarativeBootstrapException("bootstrap_request_identity_conflict");
        return existing;
    }
}
