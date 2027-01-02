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
            || request.DeclarativePlanOptions is null || request.Composition is null
                && request.DeclarativePlanOptions is { Delete: null, Unlist: null, PublishStoreProfile: null, ActivateStoreTool: null, MaterializeAepTool: null })
            throw new DeclarativeBootstrapException("bootstrap_declarative_approval_required");
        var owner = request.DeclarativePlanOptions is { PublishStoreProfile: not null } or { ActivateStoreTool: not null }
            ? ResourceScopeRef.Instance
            : request.DeclarativePlanOptions.MaterializeAepTool is not null ? AepToolOwner(request.Target)
            : request.DeclarativePlanOptions.Delete is { } delete ? DeleteOwner(request.Target, delete.Target, delete.PackDeployment is not null)
            : request.DeclarativePlanOptions.Unlist is { } unlist ? UnlistOwner(request.Target, unlist.Target) :
            (request.Composition!.Scope, request.DeclarativePlanOptions.PlannedWorkspace, request.Target) switch
            {
                (BootstrapProfileScope.Workspace, { TenantId: var tenant }, null) when tenant != Guid.Empty => ResourceScopeRef.Tenant(tenant),
                (BootstrapProfileScope.Workspace, null, { TenantId: not null, WorkspaceId: { } workspace }) => ResourceScopeRef.Workspace(workspace),
                (BootstrapProfileScope.Tenant, null, { TenantId: { } tenant, WorkspaceId: null }) => ResourceScopeRef.Tenant(tenant),
                (BootstrapProfileScope.Instance, null, null) => ResourceScopeRef.Instance,
                _ => throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid")
            };
        var applicationId = DeclarativeApplicationId(owner, requestId);
        var name = applicationId.ToString("N");
        if (await FindDeclarativeApplicationAsync(owner, name, request.ExpectedDigest, actor, request.SupersedesApplicationId, cancellationToken) is { } prior)
            return prior;

        var selection = new BootstrapProfileSelection(request.Profiles ?? [], request.Target, request.Bindings,
            request.Source, request.Applications, request.Inputs)
        {
            Composition = request.Composition,
            Variant = request.Variant,
            ExpectedProfiles = request.DeclarativePlanOptions is { Delete: not null } or { Unlist: not null } or { Replace: not null } or { PublishStoreProfile: not null }
                or { ActivateStoreTool: not null } or { MaterializeAepTool: not null } ? request.ExpectedProfiles : null,
            DeclarativePlanOptions = request.DeclarativePlanOptions
        };
        BootstrapInputSelectionValidation.Validate(selection.Inputs);
        var preview = await PreviewAsync(selection, actor, cancellationToken);
        if (selection.Inputs?.Any(input => !preview.Inputs.Any(declaration =>
                declaration.Profile == input.Profile && declaration.Configuration == input.Configuration)) == true)
            throw new DeclarativeBootstrapException("bootstrap_input_selection_invalid");
        var plan = preview.DeclarativePlan ?? throw new DeclarativeBootstrapException("bootstrap_declarative_approval_required");
        return await PersistDeclarativeApprovalAsync(owner, applicationId, requestId, request.SupersedesApplicationId,
            selection, preview, plan, request.ExpectedDigest, actor, BootstrapApplicationSource.Manual, cancellationToken);
    }

    private async Task<BootstrapApplicationResource> PersistDeclarativeApprovalAsync(ResourceScopeRef owner, Guid applicationId, Guid requestId,
        Guid? supersedes, BootstrapProfileSelection selection, BootstrapCompositionPreview preview, BootstrapDeclarativePlan plan,
        string expectedFingerprint, Guid actor, BootstrapApplicationSource source, CancellationToken cancellationToken)
    {
        var name = applicationId.ToString("N");
        var approved = BootstrapDeclarativeJournal.Approve(applicationId, plan, expectedFingerprint, actor);
        var approvedOwner = plan.Target.ExistingScope ?? (plan.Target.PlannedWorkspace is { } planned
            ? ResourceScopeRef.Tenant(planned.TenantId) : throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid"));
        if (owner != approvedOwner) throw new DeclarativeBootstrapException("bootstrap_plan_scope_or_budget_invalid");
        var started = timeProvider.GetUtcNow();
        try { await RequireExplicitAepAuthorityAsync(plan, started, cancellationToken); }
        catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
        await applicationLock.Admission.WaitAsync(cancellationToken);
        try
        {
            if (await FindDeclarativeApplicationAsync(owner, name, expectedFingerprint, actor, supersedes, cancellationToken) is { } duplicate)
                return duplicate;
            using var system = scopes.PushSystem();
            if (supersedes is { } previousId)
                await RequirePriorDeclarationAsync(owner, selection.Target?.TenantId, previousId, approved.ApprovedPlan, cancellationToken);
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
                    Source = source,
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
                    DeclarativeExecution = approved,
                    SupersedesApplicationId = supersedes
                }
            };
            try { return (await store.PutExactAsync(owner, resource, null, true, cancellationToken)).Value; }
            catch (ResourceConcurrencyException)
            {
                if (await FindDeclarativeApplicationAsync(owner, name, expectedFingerprint, actor, supersedes, cancellationToken) is { } concurrent)
                    return concurrent;
                throw;
            }
        }
        finally { applicationLock.Admission.Release(); }
    }

    private static Guid DeclarativeApplicationId(ResourceScopeRef owner, Guid requestId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{owner.Value}/{requestId:N}")).AsSpan(0, 16));

    private async Task RequirePriorDeclarationAsync(ResourceScopeRef owner, Guid? tenantId, Guid previousId,
        BootstrapDeclarativePlan approved, CancellationToken cancellationToken)
    {
        var previousName = previousId.ToString("N");
        var saved = await store.GetExactAsync<BootstrapApplicationResource>(
            new(owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, previousName), cancellationToken);
        if (saved is null && owner.Kind == ResourceScopeKind.Workspace && tenantId is { } tenant)
            saved = await store.GetExactAsync<BootstrapApplicationResource>(
                new(ResourceScopeRef.Tenant(tenant), ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, previousName), cancellationToken);

        var current = saved?.Value;
        var prior = current?.Definition.DeclarativeExecution;
        if (prior is null || prior.ApplicationId != previousId || prior.ApprovedPlan.ActorPrincipalId != approved.ActorPrincipalId
            || current!.Definition.Status == BootstrapApplicationStatus.Running
            || (prior.CreatedWorkspace?.WorkspaceId is { } workspace
                ? approved.Target.ExistingScope != ResourceScopeRef.Workspace(workspace)
                : prior.ApprovedPlan.Target != approved.Target))
            throw new DeclarativeBootstrapException("bootstrap_prior_approval_unavailable");
        if (prior.Steps.Any(step => step.State is BootstrapDeclarativeStepState.Running or BootstrapDeclarativeStepState.Uncertain))
            throw new DeclarativeBootstrapException("bootstrap_execution_reconciliation_required");
        if (prior.ApprovedPlan.Fingerprint == approved.Fingerprint)
            throw new DeclarativeBootstrapException("bootstrap_resume_existing_approval");
    }

    private async Task<BootstrapApplicationResource?> FindDeclarativeApplicationAsync(ResourceScopeRef owner, string name,
        string expectedFingerprint, Guid actor, Guid? supersedes, CancellationToken cancellationToken)
    {
        using var system = scopes.PushSystem();
        var existing = (await store.GetExactAsync<BootstrapApplicationResource>(new(owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication, name), cancellationToken))?.Value;
        if (existing is null) return null;
        if (existing.Definition.ActorPrincipalId != actor || existing.Definition.SupersedesApplicationId != supersedes
            || existing.Definition.DeclarativeExecution is not { } recorded
            || !string.Equals(recorded.ApprovedPlan.Fingerprint, expectedFingerprint, StringComparison.Ordinal))
            throw new DeclarativeBootstrapException("bootstrap_request_identity_conflict");
        return existing;
    }
}
