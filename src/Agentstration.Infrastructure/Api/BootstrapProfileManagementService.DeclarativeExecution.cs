using Agentstration.Bootstrap.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Packs;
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
            foreach (var deletion in execution.ApprovedPlan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Delete))
            {
                var step = execution.Steps.Single(entry => entry.Id == deletion.Id);
                if (step.State is BootstrapDeclarativeStepState.Running or BootstrapDeclarativeStepState.Uncertain
                    && await ObservePackDeleteAsync(application, deletion, step.Key, actorPrincipalId, cancellationToken) is null)
                    throw new DeclarativeBootstrapException("bootstrap_execution_reconciliation_required");
            }
            if (execution.CancellationRequested || application.Definition.CancellationRequested
                || BootstrapPackApplication.RequiresNewUpgradeApproval(application.Definition.Error)
                || execution.Steps.Any(step => step.State is BootstrapDeclarativeStepState.AwaitingApproval
                    or BootstrapDeclarativeStepState.Blocked or BootstrapDeclarativeStepState.Failed))
                throw new DeclarativeBootstrapException("bootstrap_execution_requires_new_approval");
            try { await RequireDeclarativeAepAuthorityAsync(application, execution.ApprovedPlan, cancellationToken); }
            catch (BootstrapApprovedPreflightException exception) { throw new DeclarativeBootstrapException(exception.Code, exception); }
            await VerifyUnlistResumeAsync(application, execution, actorPrincipalId, cancellationToken);
            return await SaveDeclarativeStateAsync(application, execution with { Lease = null }, BootstrapApplicationStatus.Running,
                null, cancellationToken);
        }
        finally { applicationLock.State.Release(); }
    }

    private async Task<BootstrapApplicationResource?> CancelDeclarativeAsync(BootstrapApplicationResource application,
        Guid actorPrincipalId, CancellationToken cancellationToken)
    {
        if (application.Definition.ActorPrincipalId != actorPrincipalId) return null;
        if (application.Definition.CancellationRequested)
        {
            await CancelUnstartedAepEnrollmentAsync(application, actorPrincipalId, cancellationToken);
            return application;
        }
        if (application.Definition.Status is not (BootstrapApplicationStatus.Running or BootstrapApplicationStatus.Interrupted))
            return application;
        var existing = application.Definition.DeclarativeExecution!;
        if (existing.ApprovedPlan.PackDeployments is { Count: > 0 }
            && existing.Steps.All(step => step.State is BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained))
            return application;
        var execution = BootstrapDeclarativeJournal.Cancel(existing, timeProvider.GetUtcNow());
        var status = execution.ApprovedPlan.PackDeployments is { Count: > 0 } || application.Definition.Status == BootstrapApplicationStatus.Running
            && execution.Steps.Any(step => step.State is BootstrapDeclarativeStepState.Running or BootstrapDeclarativeStepState.Uncertain)
            ? BootstrapApplicationStatus.Running : BootstrapApplicationStatus.Cancelled;
        var cancelled = await SaveDeclarativeStateAsync(application, execution, status, null, cancellationToken);
        await CancelUnstartedAepEnrollmentAsync(cancelled, actorPrincipalId, cancellationToken);
        return cancelled;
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
            try
            {
                if (execution.ApprovedPlan.PackDeployments is { Count: > 0 })
                    await FinishPackApplicationAsync(application, execution, claim, actor, !execution.CancellationRequested, cancellationToken);
            }
            catch (BootstrapApprovedPreflightException exception) when (BootstrapPackApplication.RequiresNewUpgradeApproval(exception.Code)
                || exception.Code == VariantEvidenceChanged)
            {
                await FinishPackApplicationAsync(application, execution, claim, actor, success: false, cancellationToken);
                _ = await SaveDeclarativeStateAsync(await ReloadDeclarativeApplicationAsync(application, cancellationToken), execution,
                    BootstrapApplicationStatus.Failed, exception.Code, cancellationToken);
                return true;
            }
            await CompleteDeclarativeExecutionAsync(await ReloadDeclarativeApplicationAsync(application, cancellationToken), execution, cancellationToken);
            return true;
        }
        if (next.State is not (BootstrapDeclarativeStepState.Pending or BootstrapDeclarativeStepState.AwaitingProvider))
        {
            if (execution.ApprovedPlan.PackDeployments is { Count: > 0 })
                await FinishPackApplicationAsync(application, execution, claim, actor, success: false, cancellationToken);
            var state = execution.CancellationRequested && execution.ApprovedPlan.PackDeployments is { Count: > 0 }
                ? BootstrapApplicationStatus.Cancelled : BootstrapApplicationStatus.Interrupted;
            _ = await SaveDeclarativeStateAsync(await ReloadDeclarativeApplicationAsync(application, cancellationToken), execution,
                state, next.Code, cancellationToken);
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
        catch (BootstrapDerivedEffectFailedException exception)
        {
            await InterruptDeclarativeActionAsync(application, claim, action.Id, BootstrapDeclarativeStepState.Failed, exception.Code);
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
        await RequireDeclarativeAepAuthorityAsync(application, execution.ApprovedPlan, cancellationToken);
        if (action.PackVariant is not null)
            return await ExecutePackVariantEffectAsync(application, execution, claim, action, key, actor, cancellationToken) ?? throw VariantChanged();
        if (action.ProvisionalCatalogues is { Count: > 0 })
            return await ExecuteApprovedAepEnrollmentAsync(application, execution, claim, action, key, actor, cancellationToken);
        if (action.AepToolMaterialization is not null)
        {
            _ = await ResolveTargetContextAsync(application.Definition.Selection?.Target, actor, cancellationToken);
            using var system = scopes.PushSystem();
            return await (aepTools ?? throw new BootstrapApprovedPreflightException("bootstrap_aep_tool_unavailable"))
                .ExecuteAsync(execution, action, key, token => RequireDeclarativeFenceAsync(application, claim, token), cancellationToken);
        }
        if (action.StoreToolActivation is not null)
            return await ExecuteStoreToolActivationAsync(application, execution, claim, action, key, cancellationToken);
        if (action.StoreProfilePublication is not null)
            return await ExecuteStoreProfilePublicationAsync(application, execution, claim, action, key, cancellationToken);
        if (action.SchemaPublication is not null)
            return await ExecuteReplacementPublicationAsync(application, execution, claim, action, key, actor, cancellationToken);
        if (action.SchemaMigration is not null)
            return await ExecuteSchemaMigrationAsync(application, execution, claim, action, key, actor, cancellationToken);
        if (action.Kind == BootstrapDeclarativeActionKind.Delete)
            return await ExecuteDeleteAsync(application, claim, action, key, actor, cancellationToken);
        if (action.Kind == BootstrapDeclarativeActionKind.Unlist)
            return await ExecuteUnlistAsync(application, execution, claim, action, key, actor, cancellationToken);

        var selection = application.Definition.Selection ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_composition_unavailable");
        var (nativeSelection, nativeExecution, nativeAction) = ReadAepExecutionSelection(selection, execution, action);
        if (action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace)
        {
            if (execution.ApprovedPlan.Target.PlannedWorkspace is not { } target || execution.ReservedWorkspaceUid is not { } reserved
                || approvedWorkspaceAdministration is null)
                throw new BootstrapApprovedPreflightException("bootstrap_execution_workspace_command_unavailable");
            using var tenant = scopes.PushTenant(actor, target.TenantId);
            await VerifyProspectiveConfigurationAsync(nativeSelection, nativeExecution.ApprovedPlan, target.TenantId, cancellationToken);
            await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
            var workspace = await approvedWorkspaceAdministration.CreateApprovedBootstrapWorkspaceAsync(target.TenantId, reserved, target.Name,
                target.DisplayName ?? target.Name, cancellationToken);
            return new(key, null, null, new(workspace.TenantId, workspace.Id), WorkspaceName: workspace.Name);
        }

        var targetScope = execution.CreatedWorkspace ?? nativeSelection.Target;
        using var operationScope = PushTargetScope(await ResolveTargetContextAsync(targetScope, actor, cancellationToken));
        var address = ExactAddress(execution, action);
        await CheckDerivedPrerequisitesAsync(execution, action, cancellationToken);
        var isPack = IsPackAction(action);
        var derived = BootstrapDeclarativeJournal.RequiresDerivedReceipt(action);
        if (isPack)
        {
            if (packApplication is null || targetScope?.WorkspaceId is not { } workspace)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_pack_deployment_unavailable");
            await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
            await packApplication.AdmitAsync(execution, action, ResourceScopeRef.Workspace(workspace), cancellationToken);
        }
        BootstrapDeclarativeEffectReceipt receipt;
        ResourceGovernance? appliedGovernance = null;
        if (derived)
        {
            var observed = await bootstrap.ApplyApprovedResourceAsync(nativeSelection, targetScope, nativeExecution, nativeAction, address, actor,
                token => RequireDerivedActionFenceAsync(application, execution, claim, action, token), cancellationToken, packApplication?.Authority, key);
            receipt = new(key, address, null)
            {
                Derived = observed ?? throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed")
            };
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.Retain)
        {
            await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
            if (action.ExpectedPack is not null)
                await bootstrap.ApplyApprovedResourceAsync(nativeSelection, targetScope, nativeExecution, nativeAction, address, actor,
                    token => RequireDeclarativeFenceAsync(application, claim, token), cancellationToken, packApplication?.Authority,
                    observeOnly: true);
            receipt = await CheckRetainedEffectAsync(execution, action, address, key, cancellationToken);
            appliedGovernance = action.ExpectedGovernance;
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.Create)
        {
            await bootstrap.ApplyApprovedResourceAsync(nativeSelection, targetScope, nativeExecution, nativeAction, address, actor,
                token => RequireCreationFenceAsync(application, execution, claim, action, actor, token), cancellationToken, packApplication?.Authority);
            var created = await ReadPlanResourceAsync(address, cancellationToken);
            if (created is null || !MatchesCreatedEffect(execution, action, address, created))
                throw new InvalidOperationException("The approved native effect returned no exact application receipt.");
            receipt = await AddNativePublicationAsync(new(key, address, created.Revision), address, cancellationToken)
                ?? throw new InvalidOperationException("The approved native publication has no exact receipt.");
            appliedGovernance = created.Governance;
        }
        else
            throw new BootstrapApprovedPreflightException("bootstrap_declarative_action_unavailable");
        receipt = await AddStoreStateProofAsync(execution, action, receipt, cancellationToken);
        await RecordPackEffectAsync(application, execution, claim, action, receipt, targetScope, appliedGovernance, cancellationToken);
        return receipt;
    }

    private async Task ReconcileDeclarativeActionAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativeStep step, Guid actor, CancellationToken cancellationToken)
    {
        var action = execution.ApprovedPlan.Actions.Single(item => item.Id == step.Id);
        BootstrapDeclarativeEffectReceipt? observed = null;
        if (action.PackVariant is not null)
        {
            try
            {
                observed = await ExecutePackVariantEffectAsync(application, execution, claim, action, step.Key, actor,
                    cancellationToken, observeOnly: execution.CancellationRequested);
            }
            catch (Exception exception) when (exception is BootstrapApprovedPreflightException or ResourceConcurrencyException
                or FlowConcurrencyException or PackValidationException or DeclarativeBootstrapException)
            { }
        }
        else if (action.ProvisionalCatalogues is { Count: > 0 })
        {
            observed = await ObserveApprovedAepEnrollmentAsync(application, execution, action, step.Key, actor, cancellationToken);
        }
        else if (action.AepToolMaterialization is not null)
        {
            using var system = scopes.PushSystem();
            if (aepTools is not null)
                observed = await aepTools.ObserveAsync(execution, action, step.Key, cancellationToken);
        }
        else if (action.StoreToolActivation is not null)
        {
            using var system = scopes.PushSystem();
            observed = await ObserveStoreToolActivationAsync(execution.ApplicationId, action, step.Key, cancellationToken);
        }
        else if (action.StoreProfilePublication is not null)
        {
            using var system = scopes.PushSystem();
            observed = await ObserveStoreProfilePublicationAsync(execution.ApplicationId, action, step.Key, cancellationToken);
        }
        else if (action.SchemaPublication is not null)
        {
            observed = await ReconcileReplacementPublicationAsync(application, execution, action, step.Key, actor, cancellationToken);
        }
        else if (action.SchemaMigration is not null)
        {
            observed = await ReconcileSchemaMigrationAsync(application, execution, action, step.Key, actor, cancellationToken);
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.Delete)
        {
            observed = await ObservePackDeleteAsync(application, action, step.Key, actor, cancellationToken);
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.Unlist)
        {
            observed = await ReconcileUnlistAsync(application, execution, action, step.Key, actor, cancellationToken);
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace && execution.ReservedWorkspaceUid is { } uid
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
        else if (IsPackAction(action) || BootstrapDeclarativeJournal.RequiresDerivedReceipt(action))
        {
            var selection = application.Definition.Selection;
            var target = execution.CreatedWorkspace ?? selection?.Target;
            using var scope = PushTargetScope(await ResolveTargetContextAsync(target, actor, cancellationToken));
            var address = ExactAddress(execution, action);
            ResourceGovernance? appliedGovernance = null;
            try
            {
                var native = selection is null ? default : ReadAepExecutionSelection(selection, execution, action);
                if (BootstrapDeclarativeJournal.RequiresDerivedReceipt(action) && selection is not null)
                {
                    if (!execution.CancellationRequested)
                        await CheckDerivedPrerequisitesAsync(execution, action, cancellationToken);
                    var derived = execution.CancellationRequested ? await ObserveDerivedAsync(cancellationToken, cancelled: true)
                        : await ExecuteUnderDeclarativeLeaseAsync(application, claim,
                            token => ObserveDerivedAsync(token, cancelled: false), cancellationToken);
                    if (derived is not null) observed = new(step.Key, address, null) { Derived = derived };

                    Task<BootstrapDerivedEffectReceipt?> ObserveDerivedAsync(CancellationToken token, bool cancelled) =>
                        bootstrap.ApplyApprovedResourceAsync(native.Selection!, target, native.Execution!, native.Action!, address, actor,
                            fence => RequireDerivedActionFenceAsync(application, execution, claim, action, fence, allowCancellation: cancelled), token,
                            packApplication?.Authority, step.Key, observeOnly: true, continueConfirmedPartial: !cancelled);
                }
                else if (action.Kind == BootstrapDeclarativeActionKind.Retain)
                {
                    if (action.ExpectedPack is not null && selection is not null)
                        await bootstrap.ApplyApprovedResourceAsync(native.Selection!, target, native.Execution!, native.Action!, address, actor,
                            token => RequireDeclarativeFenceAsync(application, claim, token, allowCancellation: true),
                            cancellationToken, packApplication?.Authority, observeOnly: true);
                    observed = await CheckRetainedEffectAsync(execution, action, address, step.Key, cancellationToken);
                    appliedGovernance = action.ExpectedGovernance;
                }
                else if (await ReadPlanResourceAsync(address, cancellationToken) is { } current
                    && current.Governance.AppliedBy?.ApplicationId == execution.ApplicationId)
                {
                    observed = await AddNativePublicationAsync(new(step.Key, address, current.Revision), address, cancellationToken);
                    appliedGovernance = current.Governance;
                }
                if (observed is not null)
                {
                    observed = await AddStoreStateProofAsync(execution, action, observed, cancellationToken);
                    await RecordPackEffectAsync(application, execution, claim, action, observed, target, appliedGovernance, cancellationToken,
                        allowCancellation: true);
                }
            }
            catch (BootstrapDerivedEffectFailedException exception)
            {
                await InterruptDeclarativeActionAsync(application, claim, action.Id, BootstrapDeclarativeStepState.Failed, exception.Code);
                return;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { observed = null; }
            catch (Exception exception) when (exception is not (OperationCanceledException or ResourceConcurrencyException)) { observed = null; }
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.Create)
        {
            using var scope = PushTargetScope(await ResolveTargetContextAsync(execution.CreatedWorkspace ?? application.Definition.Selection?.Target,
                actor, cancellationToken));
            var address = ExactAddress(execution, action);
            var current = await ReadPlanResourceAsync(address, cancellationToken);
            if (current is not null && MatchesCreatedEffect(execution, action, address, current))
            {
                observed = await AddNativePublicationAsync(new(step.Key, address, current.Revision), address, cancellationToken);
                if (observed is not null)
                    observed = await AddStoreStateProofAsync(execution, action, observed, cancellationToken);
            }
        }
        else if (action.Kind == BootstrapDeclarativeActionKind.Retain)
        {
            using var scope = PushTargetScope(await ResolveTargetContextAsync(execution.CreatedWorkspace ?? application.Definition.Selection?.Target,
                actor, cancellationToken));
            try
            {
                observed = await CheckRetainedEffectAsync(execution, action, ExactAddress(execution, action), step.Key, cancellationToken);
                observed = await AddStoreStateProofAsync(execution, action, observed, cancellationToken);
            }
            catch (BootstrapApprovedPreflightException) { }
        }
        if (observed is not null)
        {
            await CommitDeclarativeReceiptAsync(application, claim, step.Id, observed, cancellationToken);
            return;
        }
        var latest = await ReloadDeclarativeApplicationAsync(application, cancellationToken);
        var reconciled = latest.Definition.DeclarativeExecution!;
        var status = reconciled.CancellationRequested ? BootstrapApplicationStatus.Cancelled : BootstrapApplicationStatus.Interrupted;
        if (reconciled.CancellationRequested && reconciled.ApprovedPlan.PackDeployments is { Count: > 0 })
        {
            await FinishPackApplicationAsync(latest, reconciled, claim, actor, success: false, cancellationToken);
            latest = await ReloadDeclarativeApplicationAsync(latest, cancellationToken);
        }
        _ = await SaveDeclarativeStateAsync(latest, reconciled, status,
            "bootstrap_execution_reconciliation_required", cancellationToken);
    }

    private static bool IsPackAction(BootstrapDeclarativePlanAction action) =>
        action.ExpectedPack is not null || action.PackConsumers is { Count: > 0 };

    private async Task CheckDerivedPrerequisitesAsync(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action,
        CancellationToken cancellationToken)
    {
        var outputs = execution.Steps.Where(step => action.DependsOn.Contains(step.Id, StringComparer.Ordinal))
            .SelectMany(step => step.Receipt?.Derived?.Outputs ?? []);
        foreach (var output in outputs)
        {
            var current = await ReadPlanResourceAsync(output.Address, cancellationToken);
            if (current is null || current.Revision.Uid != output.Revision.Uid || current.Revision.Generation != output.Revision.Generation
                || current.Revision.ETag != output.Revision.ETag)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed");
        }
    }

    private async Task RecordPackEffectAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action, BootstrapDeclarativeEffectReceipt receipt,
        BootstrapApplicationTarget? target, ResourceGovernance? appliedGovernance, CancellationToken cancellationToken,
        bool allowCancellation = false)
    {
        if (!IsPackAction(action)) return;
        if (packApplication is null || target?.WorkspaceId is not { } workspace)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_pack_deployment_unavailable");
        BootstrapDeclarativeJournal.ValidateReceipt(execution, action, receipt);
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken, allowCancellation);
        if (BootstrapStoreProducerBinding.IsBinding(action))
        {
            await CheckStoreProducerPrerequisitesAsync(execution, action, cancellationToken);
            var output = receipt.Derived!.Outputs.Single();
            var current = await ReadPlanResourceAsync(output.Address, cancellationToken);
            if (current?.Revision != output.Revision)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_native_revision_changed");
            appliedGovernance = current.Governance;
        }
        await packApplication.RecordAsync(execution, action, receipt, ResourceScopeRef.Workspace(workspace),
            appliedGovernance, cancellationToken);
    }

    private async Task FinishPackApplicationAsync(BootstrapApplicationResource application, BootstrapDeclarativeExecution execution,
        BootstrapDeclarativeExecutionLease claim, Guid actor, bool success, CancellationToken cancellationToken)
    {
        var target = execution.CreatedWorkspace ?? application.Definition.Selection?.Target;
        if (!success && target?.WorkspaceId is null) return;
        if (packApplication is null || target?.WorkspaceId is not { } workspace)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_pack_deployment_unavailable");
        using var operationScope = PushTargetScope(await ResolveTargetContextAsync(target, actor, cancellationToken));
        if (success && execution.ApprovedPlan.PackDeployments?.Any(item => item.VariantTransition is not null) == true)
            await VerifyPackVariantReceiptsAsync(execution, cancellationToken);
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken, allowCancellation: !success);
        await packApplication.FinishAsync(execution, ResourceScopeRef.Workspace(workspace), success, cancellationToken,
            token => RequireDeclarativeFenceAsync(application, claim, token, allowCancellation: !success));
    }

    private static bool MatchesCreatedEffect(BootstrapDeclarativeExecution execution, BootstrapDeclarativePlanAction action,
        ScopedResourceAddress address, PlanResourceRevision current)
    {
        if (current.Governance.AppliedBy?.ApplicationId != execution.ApplicationId) return false;
        if (action.Manifest is not { ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged, Catalog: { } unit }) return true;
        var extension = unit.Aep?.Installation.ExtensionId ?? unit.ProvisionalAep?.Installation.ExtensionId;
        var version = unit.Aep?.Installation.ExtensionVersion ?? unit.ProvisionalAep?.Installation.ExtensionVersion;
        return current.Revision.Generation == 1 && current.Governance.AppliedBy.TargetScope == address.ScopeRef
            && current.Governance.Origin is { Kind: ResourceOriginKind.Extension } origin
            && origin.Reference == extension && origin.Version == version
            && current.Governance.ManagedBy?.Kind == ResourceManagementAuthorityKind.ExtensionInstallation;
    }

    private async Task<BootstrapDeclarativeEffectReceipt> CheckRetainedEffectAsync(BootstrapDeclarativeExecution execution,
        BootstrapDeclarativePlanAction action, ScopedResourceAddress address, string key, CancellationToken cancellationToken)
    {
        address = action.RetainedPackVariantModel ?? address;
        if (action.RetainedProjectionFlow is { } retained
            && (planFlows is null || await planFlows.GetVersionExactAsync(address.ScopeRef,
                new(retained.Flow.Address.Name, retained.Flow.Address.Namespace), retained.Flow.Revision.Version!, cancellationToken)
                is not { } retainedPublication || retainedPublication.Value.ResourceUid != retained.Flow.Revision.Uid
                || retainedPublication.ETag != retained.Flow.Revision.ETag || retainedPublication.Value.DefinitionHash != retained.DefinitionHash))
            throw new BootstrapApprovedPreflightException("bootstrap_pack_upgrade_native_revision_changed");
        var current = await ReadPlanResourceAsync(address, cancellationToken, action.Manifest is null ? action.ExpectedRevision?.Version : null);
        if (current is null || action.ExpectedRevision is not { } pinned || current.Revision.Uid != pinned.Uid
            || current.Revision.Generation != pinned.Generation || current.Revision.ETag != pinned.ETag)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_borrowed_revision_changed");
        if (action.ExpectedGovernance is { } governance && governance != current.Governance)
            throw new BootstrapApprovedPreflightException("bootstrap_plan_managed_authority_required");
        if (action.Manifest is { ManagementIntent: ResourceManifestManagementIntent.ExtensionManaged } publication
            && (managedTypes is null || !await managedTypes.CanPlanAsync(publication, current.Revision.ETag, cancellationToken)))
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
                || authorized.Evidence.Generation != pinned.Generation || authorized.Evidence.ETag != pinned.ETag
                || address.Kind == FlowResourceKinds.Flow && authorized.Evidence.Version != pinned.Version)
                throw new BootstrapApprovedPreflightException("bootstrap_plan_dependency_use_unavailable");
        }
        return new(key, address, pinned);
    }

    private async Task<T> ExecuteUnderDeclarativeLeaseAsync<T>(BootstrapApplicationResource application,
        BootstrapDeclarativeExecutionLease claim, Func<CancellationToken, Task<T>> effect, CancellationToken cancellationToken)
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
                    await RequireDeclarativeFenceAsync(application, claim, stopHeartbeat.Token, revalidatePolicy: false);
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
        BootstrapDeclarativeExecutionLease claim, CancellationToken cancellationToken, bool allowCancellation = false, bool revalidatePolicy = true)
    {
        await applicationLock.State.WaitAsync(cancellationToken);
        try
        {
            var current = await ReloadDeclarativeApplicationAsync(application, cancellationToken);
            if (current.Definition.CancellationRequested && !allowCancellation)
                throw new OperationCanceledException("The application cancellation has been accepted.", cancellationToken);
            var record = current.Definition.DeclarativeExecution!;
            if (record.Lease?.Fence != claim.Fence || record.Lease.Worker != claim.Worker || record.Lease.ExpiresAt <= timeProvider.GetUtcNow())
                throw new ResourceConcurrencyException("The approved application lease no longer belongs to the worker.");
            if (revalidatePolicy && !allowCancellation)
                await RequireDeclarativeAepAuthorityAsync(current, record.ApprovedPlan, cancellationToken);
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
            if (execution.ApprovedPlan.PackDeployments is { Count: > 0 })
                _ = await SaveDeclarativeStateAsync(current, execution, BootstrapApplicationStatus.Running, null, cancellationToken);
            else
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
        if (step.State != BootstrapDeclarativeStepState.Running
            && !(step.State == BootstrapDeclarativeStepState.Uncertain && status == BootstrapDeclarativeStepState.Failed))
            return;
        if (status == BootstrapDeclarativeStepState.AwaitingProvider && step.Attempts >= BootstrapDeclarativeJournal.MaximumAttempts)
        {
            status = BootstrapDeclarativeStepState.Blocked;
            code = "bootstrap_execution_retry_limit";
        }
        var next = BootstrapDeclarativeJournal.Interrupt(execution, claim, actionId, status, code, timeProvider.GetUtcNow());
        var applicationStatus = current.Definition.CancellationRequested && status == BootstrapDeclarativeStepState.Uncertain
            || execution.ApprovedPlan.PackDeployments is { Count: > 0 }
                && status is BootstrapDeclarativeStepState.AwaitingApproval or BootstrapDeclarativeStepState.Blocked or BootstrapDeclarativeStepState.Failed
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
