using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private static readonly TimeSpan DeclarativeLeaseDuration = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DeclarativeLeaseHeartbeat = TimeSpan.FromSeconds(30);

    private bool CanProcessDeclarativeApplication(BootstrapApplicationResource application)
    {
        var lease = application.Definition.DeclarativeExecution?.Lease;
        return lease is null || lease.Worker == applicationLock.Owner || lease.ExpiresAt <= timeProvider.GetUtcNow();
    }

    public async Task<BootstrapApplicationResource?> ResumeDeclarativeAsync(string applicationId, BootstrapDeclarativeResumeRequest request,
        Guid actorPrincipalId, CancellationToken cancellationToken)
    {
        await EnsurePlatformAdministratorAsync(actorPrincipalId, cancellationToken);
        await applicationLock.State.WaitAsync(cancellationToken);
        try
        {
            using var system = scopes.PushSystem();
            var application = (await store.GetAsync<BootstrapApplicationResource>(new(BootstrapKinds.BootstrapApplication, applicationId),
                cancellationToken))?.Value;
            if (application is null || application.Definition.DeclarativeExecution is not { } execution
                || application.Definition.ActorPrincipalId != actorPrincipalId)
                return null;
            if (!string.Equals(execution.ApprovedPlan.Fingerprint, request.ExpectedFingerprint, StringComparison.Ordinal))
                throw new DeclarativeBootstrapException("bootstrap_plan_approval_stale");
            if (application.Definition.Status is BootstrapApplicationStatus.Succeeded or BootstrapApplicationStatus.Running)
                return application;
            if (execution.CancellationRequested || application.Definition.CancellationRequested
                || execution.Steps.Any(step => step.State is BootstrapDeclarativeStepState.AwaitingApproval
                    or BootstrapDeclarativeStepState.Blocked or BootstrapDeclarativeStepState.Failed))
                throw new DeclarativeBootstrapException("bootstrap_execution_requires_new_approval");
            return await SaveDeclarativeStateAsync(application, execution with { Lease = null }, BootstrapApplicationStatus.Running,
                null, cancellationToken);
        }
        finally { applicationLock.State.Release(); }
    }

    private async Task<BootstrapApplicationResource?> CancelDeclarativeAsync(BootstrapApplicationResource application,
        Guid actorPrincipalId, CancellationToken cancellationToken)
    {
        if (application.Definition.ActorPrincipalId != actorPrincipalId) return null;
        if (application.Definition.Status is not (BootstrapApplicationStatus.Running or BootstrapApplicationStatus.Interrupted)
            || application.Definition.CancellationRequested)
            return application;
        var execution = BootstrapDeclarativeJournal.Cancel(application.Definition.DeclarativeExecution!, timeProvider.GetUtcNow());
        var status = application.Definition.Status == BootstrapApplicationStatus.Running
            && execution.Steps.Any(step => step.State is BootstrapDeclarativeStepState.Running or BootstrapDeclarativeStepState.Uncertain)
            ? BootstrapApplicationStatus.Running : BootstrapApplicationStatus.Cancelled;
        return await SaveDeclarativeStateAsync(application, execution, status, null, cancellationToken);
    }

    private async Task<bool> ProcessDeclarativeActionAsync(BootstrapApplicationResource candidate, CancellationToken cancellationToken)
    {
        var application = await ReloadDeclarativeApplicationAsync(candidate, cancellationToken);
        if (application.Definition.Status != BootstrapApplicationStatus.Running) return true;
        var execution = application.Definition.DeclarativeExecution!;
        var now = timeProvider.GetUtcNow();
        if (execution.Lease is { } held && held.ExpiresAt > now && held.Worker != applicationLock.Owner) return false;
        var actor = application.Definition.ActorPrincipalId ?? throw new DeclarativeBootstrapException("bootstrap_execution_actor_required");
        try
        {
            await EnsurePlatformAdministratorAsync(actor, cancellationToken);
        }
        catch (AuthorizationDeniedException)
        {
            _ = await SaveDeclarativeStateAsync(application, execution, BootstrapApplicationStatus.Interrupted,
                "bootstrap_execution_actor_unavailable", cancellationToken);
            return true;
        }

        execution = BootstrapDeclarativeJournal.Claim(execution, applicationLock.Owner, now, DeclarativeLeaseDuration);
        if (application.Definition.CancellationRequested)
            execution = BootstrapDeclarativeJournal.Cancel(execution, now);
        var claim = execution.Lease!;
        if (execution.Steps.FirstOrDefault(step => step.State == BootstrapDeclarativeStepState.Running) is { } uncheckpointed)
            execution = BootstrapDeclarativeJournal.Interrupt(execution, claim, uncheckpointed.Id, BootstrapDeclarativeStepState.Uncertain,
                "bootstrap_execution_reconciliation_required", now);
        application = await SaveDeclarativeStateAsync(application, execution, BootstrapApplicationStatus.Running, null, cancellationToken);
        var active = execution.Steps.FirstOrDefault(step => step.State == BootstrapDeclarativeStepState.Uncertain);
        if (active is not null)
        {
            await ReconcileDeclarativeActionAsync(application, execution, claim, active, actor, cancellationToken);
            return true;
        }
        var next = execution.Steps.FirstOrDefault(step => step.State is not (BootstrapDeclarativeStepState.Committed
            or BootstrapDeclarativeStepState.Retained or BootstrapDeclarativeStepState.Cancelled));
        if (next is null)
        {
            await CompleteDeclarativeExecutionAsync(application, execution, cancellationToken);
            return true;
        }
        if (next.State is not (BootstrapDeclarativeStepState.Pending or BootstrapDeclarativeStepState.AwaitingProvider))
        {
            _ = await SaveDeclarativeStateAsync(application, execution, BootstrapApplicationStatus.Interrupted, next.Code, cancellationToken);
            return true;
        }
        var action = execution.ApprovedPlan.Actions.Single(item => item.Id == next.Id);
        var workspace = action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace ? execution.ReservedWorkspaceUid ?? Guid.NewGuid() : (Guid?)null;
        execution = BootstrapDeclarativeJournal.Begin(execution, claim, next.Id, timeProvider.GetUtcNow(), workspace);
        application = await SaveDeclarativeStateAsync(application, execution, BootstrapApplicationStatus.Running, null, cancellationToken);
        var key = execution.Steps.Single(step => step.Id == action.Id).Key;
        try
        {
            var receipt = await ExecuteUnderDeclarativeLeaseAsync(application, claim,
                token => ExecuteDeclarativeEffectAsync(application, execution, claim, action, key, actor, token), cancellationToken);
            await CommitDeclarativeReceiptAsync(application, claim, action.Id, receipt, cancellationToken);
        }
        catch (BootstrapApprovedPreflightException exception)
        {
            var state = exception.AwaitingProvider ? BootstrapDeclarativeStepState.AwaitingProvider : BootstrapDeclarativeStepState.AwaitingApproval;
            await InterruptDeclarativeActionAsync(application, claim, action.Id, state, exception.Code);
        }
        catch (ResourceConcurrencyException)
        {
            await InterruptDeclarativeActionAsync(application, claim, action.Id, BootstrapDeclarativeStepState.Uncertain,
                "bootstrap_execution_reconciliation_required");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await InterruptDeclarativeActionAsync(application, claim, action.Id, BootstrapDeclarativeStepState.Uncertain,
                "bootstrap_execution_reconciliation_required");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await InterruptDeclarativeActionAsync(application, claim, action.Id, BootstrapDeclarativeStepState.Uncertain, "bootstrap_execution_reconciliation_required");
        }
        return true;
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteDeclarativeEffectAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action,
        string key, Guid actor, CancellationToken cancellationToken)
    {
        if (action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace)
        {
            if (execution.ApprovedPlan.Target.PlannedWorkspace is not { } target || execution.ReservedWorkspaceUid is not { } reserved
                || approvedWorkspaceAdministration is null)
                throw new BootstrapApprovedPreflightException("bootstrap_execution_workspace_command_unavailable");
            using var tenant = scopes.PushTenant(actor, target.TenantId);
            await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
            var workspace = await approvedWorkspaceAdministration.CreateApprovedBootstrapWorkspaceAsync(target.TenantId, reserved, target.Name,
                target.DisplayName ?? target.Name, cancellationToken);
            return new(key, null, null, new(workspace.TenantId, workspace.Id), WorkspaceName: workspace.Name);
        }

        var selection = application.Definition.Selection ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");
        var targetScope = execution.CreatedWorkspace ?? selection.Target;
        using var operationScope = PushTargetScope(await ResolveTargetContextAsync(targetScope, actor, cancellationToken));
        var address = ExactAddress(execution, action);
        if (action.Kind == BootstrapDeclarativeActionKind.Retain)
        {
            await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
            return await CheckRetainedEffectAsync(execution, action, address, key, cancellationToken);
        }
        if (action.Kind != BootstrapDeclarativeActionKind.Create)
            throw new BootstrapApprovedPreflightException("bootstrap_declarative_action_unavailable");
        await bootstrap.ApplyApprovedResourceAsync(selection, targetScope, execution, action, address, actor,
            token => RequireDeclarativeFenceAsync(application, claim, token), cancellationToken);
        var created = await ReadPlanResourceAsync(address, cancellationToken);
        if (created is null || created.Governance.AppliedBy?.ApplicationId != execution.ApplicationId)
            throw new InvalidOperationException("The approved native effect returned no exact application receipt.");
        return new(key, address, created.Revision);
    }

    private async Task ReconcileDeclarativeActionAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativeStep step, Guid actor, CancellationToken cancellationToken)
    {
        var action = execution.ApprovedPlan.Actions.Single(item => item.Id == step.Id);
        BootstrapDeclarativeEffectReceipt? observed = null;
        if (action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace && execution.ReservedWorkspaceUid is { } uid
            && execution.ApprovedPlan.Target.PlannedWorkspace is { } planned)
        {
            using var scope = scopes.PushTenant(actor, planned.TenantId);
            var workspace = await identities.GetWorkspaceAsync(planned.TenantId, uid, cancellationToken);
            if (workspace is not null && workspace.Name == planned.Name && workspace.DisplayName == (planned.DisplayName ?? planned.Name))
            {
                if (workspace.Status == WorkspaceStatus.Active)
                    observed = new(step.Key, null, null, new(workspace.TenantId, workspace.Id), WorkspaceName: workspace.Name);
                else if (workspace.Status == WorkspaceStatus.Initializing && !application.Definition.CancellationRequested)
                    observed = await ExecuteUnderDeclarativeLeaseAsync(application, claim,
                        token => ExecuteDeclarativeEffectAsync(application, execution, claim, action, step.Key, actor, token), cancellationToken);
            }
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.Create)
        {
            using var scope = PushTargetScope(await ResolveTargetContextAsync(execution.CreatedWorkspace ?? application.Definition.Selection?.Target,
                actor, cancellationToken));
            var address = ExactAddress(execution, action);
            var current = await ReadPlanResourceAsync(address, cancellationToken);
            if (current is not null && current.Governance.AppliedBy?.ApplicationId == execution.ApplicationId)
                observed = new(step.Key, address, current.Revision);
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.Retain)
        {
            using var scope = PushTargetScope(await ResolveTargetContextAsync(execution.CreatedWorkspace ?? application.Definition.Selection?.Target,
                actor, cancellationToken));
            try { observed = await CheckRetainedEffectAsync(execution, action, ExactAddress(execution, action), step.Key, cancellationToken); }
            catch (BootstrapApprovedPreflightException) { }
        }
        if (observed is not null)
        {
            await CommitDeclarativeReceiptAsync(application, claim, step.Id, observed, cancellationToken);
            return;
        }
        var status = execution.CancellationRequested ? BootstrapApplicationStatus.Cancelled : BootstrapApplicationStatus.Interrupted;
        _ = await SaveDeclarativeStateAsync(application, execution, status, "bootstrap_execution_reconciliation_required", cancellationToken);
    }

    private async Task<BootstrapDeclarativeEffectReceipt> CheckRetainedEffectAsync(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, ScopedResourceAddress address, string key, CancellationToken cancellationToken)
    {
        var current = await ReadPlanResourceAsync(address, cancellationToken);
        if (current is null || action.ExpectedRevision is not { } pinned || current.Revision.Uid != pinned.Uid
            || current.Revision.Generation != pinned.Generation || current.Revision.ETag != pinned.ETag)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_borrowed_revision_changed");
        if (action.ExpectedGovernance is { } governance && governance != current.Governance)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_managed_authority_required");
        if (action.Manifest is null)
        {
            var owner = execution.ApprovedPlan.Target.ExistingScope
                ?? (execution.CreatedWorkspace?.WorkspaceId is { } workspace ? ResourceScopeRef.Workspace(workspace) : (ResourceScopeRef?)null);
            if (owner is not { } scope || planDependencyReader is null)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_dependency_use_unavailable");
            var authorized = await planDependencyReader.ResolveAsync(new(new(scope, address.Namespace, address.Kind, address.Name), address.Kind,
                new(new(address.Name, address.ScopeRef, address.Namespace), pinned.Version), [address.ScopeRef]), cancellationToken);
            if (authorized is null || authorized.Address != address || authorized.Evidence.Uid != pinned.Uid
                || authorized.Evidence.Generation != pinned.Generation || authorized.Evidence.ETag != pinned.ETag)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_dependency_use_unavailable");
        }
        return new(key, address, pinned);
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteUnderDeclarativeLeaseAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecutionLease claim, Func<CancellationToken, Task<BootstrapDeclarativeEffectReceipt>> effect, CancellationToken cancellationToken)
    {
        using var nativeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var stopHeartbeat = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = RenewWhileRunningAsync();
        try { return await effect(nativeCancellation.Token); }
        finally
        {
            await stopHeartbeat.CancelAsync();
            await heartbeat;
        }

        async Task RenewWhileRunningAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(DeclarativeLeaseHeartbeat, timeProvider);
                while (await timer.WaitForNextTickAsync(stopHeartbeat.Token))
                    await RequireDeclarativeFenceAsync(application, claim, stopHeartbeat.Token);
            }
            catch (OperationCanceledException) when (stopHeartbeat.IsCancellationRequested) { }
            catch
            {
                await nativeCancellation.CancelAsync();
                throw;
            }
        }
    }

    private async Task RequireDeclarativeFenceAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecutionLease claim, CancellationToken cancellationToken)
    {
        await applicationLock.State.WaitAsync(cancellationToken);
        try
        {
            var current = await ReloadDeclarativeApplicationAsync(application, cancellationToken);
            if (current.Definition.CancellationRequested)
                throw new OperationCanceledException("The application cancellation has been accepted.", cancellationToken);
            var record = current.Definition.DeclarativeExecution!;
            if (record.Lease?.Fence != claim.Fence || record.Lease.Worker != claim.Worker || record.Lease.ExpiresAt <= timeProvider.GetUtcNow())
                throw new ResourceConcurrencyException("The approved application lease no longer belongs to the worker.");
            var renewed = BootstrapDeclarativeJournal.Renew(record, claim, timeProvider.GetUtcNow(), DeclarativeLeaseDuration);
            _ = await SaveDeclarativeStateAsync(current, renewed, BootstrapApplicationStatus.Running, null, cancellationToken);
        }
        finally { applicationLock.State.Release(); }
    }

    private async Task CommitDeclarativeReceiptAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecutionLease claim,
        string action, BootstrapDeclarativeEffectReceipt receipt, CancellationToken cancellationToken)
    {
        await applicationLock.State.WaitAsync(cancellationToken);
        try
        {
            var current = await ReloadDeclarativeApplicationAsync(application, cancellationToken);
            var execution = BootstrapDeclarativeJournal.Commit(current.Definition.DeclarativeExecution!, claim, action, receipt, timeProvider.GetUtcNow());
            if (current.Definition.CancellationRequested)
                execution = BootstrapDeclarativeJournal.Cancel(execution, timeProvider.GetUtcNow());
            await CompleteDeclarativeExecutionAsync(current, execution, cancellationToken);
        }
        finally { applicationLock.State.Release(); }
    }

    private async Task InterruptDeclarativeActionAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecutionLease claim,
        string actionId, BootstrapDeclarativeStepState status, string code)
    {
        var current = await ReloadDeclarativeApplicationAsync(application, CancellationToken.None);
        var execution = current.Definition.DeclarativeExecution!;
        if (execution.Lease is not { } lease || lease.Fence != claim.Fence || lease.Worker != claim.Worker || lease.ExpiresAt <= timeProvider.GetUtcNow())
            return;
        var step = execution.Steps.Single(item => item.Id == actionId);
        if (step.State != BootstrapDeclarativeStepState.Running) return;
        if (status == BootstrapDeclarativeStepState.AwaitingProvider && step.Attempts >= BootstrapDeclarativeJournal.MaximumAttempts)
        {
            status = BootstrapDeclarativeStepState.Blocked;
            code = "bootstrap_execution_retry_limit";
        }
        var next = BootstrapDeclarativeJournal.Interrupt(execution, claim, actionId, status, code, timeProvider.GetUtcNow());
        var applicationStatus = current.Definition.CancellationRequested && status == BootstrapDeclarativeStepState.Uncertain
            ? BootstrapApplicationStatus.Running : BootstrapApplicationStatus.Interrupted;
        _ = await SaveDeclarativeStateAsync(current, next, applicationStatus, code, CancellationToken.None);
    }

    private async Task CompleteDeclarativeExecutionAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        CancellationToken cancellationToken)
    {
        var complete = execution.Steps.All(step => step.State is BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained);
        var state = execution.CancellationRequested ? BootstrapApplicationStatus.Cancelled
            : complete ? BootstrapApplicationStatus.Succeeded : BootstrapApplicationStatus.Running;
        _ = await SaveDeclarativeStateAsync(application, execution, state, null, cancellationToken);
    }

    private async Task<BootstrapApplicationResource> ReloadDeclarativeApplicationAsync(BootstrapApplicationResource application, CancellationToken cancellationToken)
    {
        using var system = scopes.PushSystem();
        var owner = application.ScopeRef ?? throw new DeclarativeBootstrapException("bootstrap_execution_scope_missing");
        return (await store.GetExactAsync<BootstrapApplicationResource>(new(owner, application.Namespace, application.Kind, application.Name), cancellationToken))?.Value
            ?? throw new DeclarativeBootstrapException("bootstrap_execution_not_found");
    }

    private async Task<BootstrapApplicationResource> SaveDeclarativeStateAsync(BootstrapApplicationResource current, BootstrapDeclarativeExecution execution,
        BootstrapApplicationStatus status, string? error, CancellationToken cancellationToken)
    {
        var persisted = current.Definition.DeclarativeExecution ?? throw new DeclarativeBootstrapException("bootstrap_execution_not_found");
        if (persisted.ApplicationId != execution.ApplicationId || persisted.ApprovedPlan.Fingerprint != execution.ApprovedPlan.Fingerprint)
            throw new DeclarativeBootstrapException("bootstrap_plan_approval_stale");
        var now = timeProvider.GetUtcNow();
        var scope = current.ScopeRef ?? throw new DeclarativeBootstrapException("bootstrap_execution_scope_missing");
        using var system = scopes.PushSystem();
        return (await store.PutExactAsync(scope, current with
        {
            Generation = checked(current.Generation + 1),
            Definition = current.Definition with
            {
                DeclarativeExecution = status == BootstrapApplicationStatus.Running ? execution : execution with { Lease = null },
                CancellationRequested = execution.CancellationRequested || current.Definition.CancellationRequested,
                Status = status,
                Target = execution.CreatedWorkspace ?? current.Definition.Target,
                CompletedAt = status == BootstrapApplicationStatus.Running ? null : now,
                Error = error
            }
        }, current.ETag, false, cancellationToken)).Value;
    }

    private static ScopedResourceAddress ExactAddress(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action)
    {
        var owner = action.Owner ?? (execution.CreatedWorkspace?.WorkspaceId is { } workspace ? ResourceScopeRef.Workspace(workspace) : null);
        if (owner is not { } scope || action.Resource is not { } resource)
            throw new BootstrapApprovedPreflightException("bootstrap_execution_resource_address_unresolved");
        return new(scope, resource.Namespace, resource.Kind, resource.Name);
    }
}
