using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed partial class FlowRunService
{
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 200;
        var now = timeProvider.GetUtcNow();
        FlowRunKey? after = null;
        while (true)
        {
            var keys = await repository.ListRecoverableRunsAsync(after, pageSize, cancellationToken);
            foreach (var key in keys)
            {
                var run = await repository.GetRunExactAsync(key.ScopeRef, key.RunId, cancellationToken)
                    ?? throw new FlowRunNotFoundException(key.RunId);
                if (run.Value.AuthorityCoordinated) continue;
                if (run.Value.Status == FlowRunStatus.WaitingForInput)
                {
                    var pending = await repository.ListInputRequestsExactAsync(key.ScopeRef, key.RunId, InputRequestStatus.Pending, cancellationToken);
                    var expired = pending.FirstOrDefault(value => value.Value.ExpiresAt <= now);
                    if (expired is not null)
                    {
                        await ExpireInputAsync(run, expired, now, cancellationToken);
                        continue;
                    }
                    if (inputRequestSink is not null)
                        foreach (var request in pending)
                            await inputRequestSink.PublishRequestedAsync(run.Value, request.Value, cancellationToken);
                    if ((await repository.ListInputRequestsExactAsync(key.ScopeRef, key.RunId, InputRequestStatus.Answered, cancellationToken)).Count > 0)
                        await queue.EnqueueAsync(new(run.Value.Id, run.Value.Scope), cancellationToken);
                    continue;
                }
                if (run.Value.Status == FlowRunStatus.WaitingForChild)
                {
                    var childRunId = run.Value.Steps.SingleOrDefault(step =>
                        step.Status == FlowStepRunStatus.Running && step.ChildFlowRunId is not null)?.ChildFlowRunId;
                    var child = childRunId is null
                        ? null
                        : await repository.GetRunExactAsync(key.ScopeRef, childRunId, cancellationToken);
                    if (child is null)
                    {
                        try
                        {
                            var pending = await repository.UpdateRunAsync(run.Value with { Status = FlowRunStatus.Pending }, run.ETag, cancellationToken);
                            await queue.EnqueueAsync(new(pending.Value.Id, pending.Value.Scope), cancellationToken);
                        }
                        catch (FlowConcurrencyException) { }
                    }
                    else if (child.Value.Status.IsTerminal())
                    {
                        await ResumeParentAfterChildAsync(child.Value, cancellationToken);
                    }
                    continue;
                }
                if (run.Value.Status == FlowRunStatus.Pending
                    || run.Value.Status == FlowRunStatus.Running
                    && (run.Value.ToolExecutionDeadline is not null
                        || run.Value.DefinitionSnapshot.Metadata.GetValueOrDefault(FlowMetadataKeys.DeferredTools) == "true"
                        || run.Value.ExecutionLeaseExpiresAt <= now))
                    await queue.EnqueueAsync(new(run.Value.Id, run.Value.Scope), cancellationToken);
            }
            if (keys.Count < pageSize) break;
            after = keys[^1];
        }
    }

    public Task<StoredFlowRun> CreateAsync(
        FlowId flowId,
        string? version,
        string? deploymentResourceId,
        FlowRunTrigger trigger,
        string? startedBy,
        string? correlationId,
        JsonElement input,
        FlowRunScope scope,
        CancellationToken cancellationToken) =>
        CreateAsync(flowId, version, deploymentResourceId, trigger, startedBy, correlationId, input, null, null, null, null, scope, cancellationToken);

    public async Task<StoredFlowRun> CreateAsync(
        FlowId flowId,
        string? version,
        string? deploymentResourceId,
        FlowRunTrigger trigger,
        string? startedBy,
        string? correlationId,
        JsonElement input,
        string? parentFlowRunId,
        string? interactionId,
        string? workTaskId,
        string? triggerMessageId,
        FlowRunScope scope,
        CancellationToken cancellationToken,
        ExecutionOriginEvidence? verifiedOrigin = null)
    {
        var resolved = await ResolveVersionAsync(scope.AccessScopeRef, flowId, version, null, cancellationToken);
        if (resolved.Metadata.GetValueOrDefault(FlowMetadataKeys.AuthorityCoordinated) == "true")
            throw new FlowValidationException("flow_authority_coordinator_required", "This Flow requires its owning operation to start it.");
        var composed = flowDefinitions is null ? new CompiledFlowComposition(resolved, null)
            : await new FlowCompositionService(flowDefinitions, contentOptions).ResolveAsync(resolved,
                new Dictionary<string, IReadOnlyList<FlowCompositionCall>>(), scope.AccessScopeRef, cancellationToken);
        resolved = composed.Definition;
        ValidateInput(resolved.Graph?.ResolveInputSchema(), input);
        var now = timeProvider.GetUtcNow();
        var runId = $"flowrun-{Guid.NewGuid():N}";
        var run = new FlowRun
        {
            FullResponseProcessorIds = outputPresentation?.FullResponseProcessorIds,
            VerifiedOrigin = (verifiedOrigin?.WithCurrentContext(LogicalContextKind.FlowRun, runId)
                ?? ExecutionOriginEvidence.User(scope.PrincipalId, runId, LogicalContextKind.FlowRun)) with
            { Delegation = scope.Delegation },
            WorkspaceId = scope.WorkspaceId,
            Id = runId,
            FlowId = flowId,
            FlowVersion = resolved.Version,
            Composition = composed.Receipt,
            DeploymentResourceId = string.IsNullOrWhiteSpace(deploymentResourceId) ? "local" : deploymentResourceId,
            Trigger = trigger,
            StartedBy = string.IsNullOrWhiteSpace(startedBy) ? "local-user" : startedBy,
            CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId,
            ParentFlowRunId = parentFlowRunId,
            InteractionId = interactionId,
            WorkTaskId = workTaskId,
            TriggerMessageId = triggerMessageId,
            Scope = scope with { Delegation = null },
            Input = input.Clone(),
            CreatedAt = now,
            DefinitionSnapshot = resolved,
            DefinitionHash = resolved.DefinitionHash,
            DefinitionScopeRef = resolved.ScopeRef,
            DefinitionState = FlowDefinitionState.Published,
            DefinitionSnapshotId = DefinitionSnapshotIdentity(resolved),
            Steps = CreateSteps(resolved, input)
        };
        var stored = await repository.CreateRunAsync(run, cancellationToken);
        RunsCreated.Add(1, new KeyValuePair<string, object?>("flow.definition.state", run.DefinitionState.ToString()));
        await EmitAsync(run.Scope.ScopeRef, run.Id, FlowRunEventType.FlowRunCreated, null, JsonSerializer.SerializeToElement(new { run.Status, run.DefinitionState }), cancellationToken);
        await queue.EnqueueAsync(new(run.Id, run.Scope), cancellationToken);
        return stored;
    }

    public async Task<StoredFlowRun> CreateDraftAsync(FlowDraft draft, FlowRunTrigger trigger, string? startedBy, string? correlationId, JsonElement input, FlowRunScope scope, CancellationToken cancellationToken, bool? persistToolResponses = null, bool? persistToolArguments = null, bool persistModelPrompt = false, bool persistModelInputBeforeReplacement = false, ModelInputOverrides? modelInputOverrides = null)
    {
        var draftScopeRef = draft.ScopeRef ?? ResourceScopeRef.Workspace(draft.WorkspaceId.Value);
        if (draft.WorkspaceId != scope.WorkspaceId || draftScopeRef != scope.AccessScopeRef)
            throw new FlowValidationException("flow_run_scope_mismatch", "The Flow Draft and execution scope must belong to the same context.");
        if (modelInputOverrides?.HasExclusions == true)
        {
            if (overrideAdmission is null)
                throw new ModelInputOverrideException("model_input_override_denied", "Processor overrides are unavailable.");
            modelInputOverrides = await overrideAdmission.AdmitAsync(modelInputOverrides, scope.Exact,
                scope.AccessScopeRef, scope.Delegation is not null, cancellationToken);
        }
        else modelInputOverrides = null;
        var validationVersion = $"0.0.0-draft.{draft.Revision}";
        var snapshot = new FlowVersion(draftScopeRef, draft.FlowId, validationVersion, draft.Description, FlowDraftSnapshotAdapter.ToPublishedDefinition(draft.Definition),
            new Dictionary<string, string>(draft.Configuration, StringComparer.Ordinal),
            timeProvider.GetUtcNow(), draft.Definition, draft.DefinitionHash);
        FlowCompositionReceipt? composition = null;
        if (flowDefinitions is not null)
        {
            snapshot = await flowDefinitions.PrepareDraftExecutionAsync(snapshot, cancellationToken);
            var compiled = await new FlowCompositionService(flowDefinitions, contentOptions).ResolveAsync(snapshot,
                new Dictionary<string, IReadOnlyList<FlowCompositionCall>>(), scope.AccessScopeRef, cancellationToken);
            snapshot = compiled.Definition;
            composition = compiled.Receipt;
        }
        ValidateInput(snapshot.Graph?.ResolveInputSchema(), input);
        var now = timeProvider.GetUtcNow();
        var runId = $"flowrun-{Guid.NewGuid():N}";
        var run = new FlowRun
        {
            FullResponseProcessorIds = outputPresentation?.FullResponseProcessorIds,
            VerifiedOrigin = ExecutionOriginEvidence.User(scope.PrincipalId, runId, LogicalContextKind.FlowRun) with { Delegation = scope.Delegation },
            WorkspaceId = scope.WorkspaceId,
            Id = runId,
            FlowId = draft.FlowId,
            FlowVersion = validationVersion,
            DefinitionState = FlowDefinitionState.Draft,
            DraftRevision = draft.Revision,
            DefinitionHash = snapshot.DefinitionHash,
            Composition = composition,
            PersistToolArguments = persistToolArguments,
            PersistToolResponses = persistToolResponses,
            PersistModelPrompt = persistModelPrompt,
            PersistModelInputBeforeReplacement = persistModelInputBeforeReplacement,
            ModelInputOverrides = modelInputOverrides,
            DefinitionScopeRef = snapshot.ScopeRef,
            DefinitionSnapshotId = $"snapshot-{Guid.NewGuid():N}",
            DeploymentResourceId = "designer",
            Trigger = trigger,
            StartedBy = string.IsNullOrWhiteSpace(startedBy) ? "local-user" : startedBy,
            CorrelationId = string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N") : correlationId,
            Scope = scope with { Delegation = null },
            Input = input.Clone(),
            CreatedAt = now,
            DefinitionSnapshot = snapshot,
            Steps = CreateSteps(snapshot, input)
        };
        var stored = await repository.CreateRunAsync(run, cancellationToken);
        RunsCreated.Add(1, new KeyValuePair<string, object?>("flow.definition.state", run.DefinitionState.ToString()));
        await EmitAsync(run.Scope.ScopeRef, run.Id, FlowRunEventType.FlowRunCreated, null, JsonSerializer.SerializeToElement(new { run.Status, run.DefinitionState, run.DraftRevision }), cancellationToken);
        await queue.EnqueueAsync(new(run.Id, run.Scope), cancellationToken);
        return stored;
    }

    public async Task<StoredInputRequest> RespondAsync(
        string runId,
        string requestId,
        JsonElement value,
        string principalId,
        FlowRunScope scope,
        CancellationToken cancellationToken)
    {
        var run = await RequiredAsync(runId, scope, cancellationToken);
        return await RespondAsync(run, requestId, value, principalId, cancellationToken);
    }

    /// <summary>
    /// Responds to a Flow Run input during trusted system or runtime processing. User-facing callers must use the
    /// overload accepting <see cref="FlowRunScope"/> so the complete durable scope is enforced.
    /// </summary>
    public async Task<StoredInputRequest> RespondAsync(
        string runId,
        string requestId,
        JsonElement value,
        string principalId,
        WorkspaceId workspaceId,
        CancellationToken cancellationToken)
    {
        var run = await RequiredAsync(workspaceId, runId, cancellationToken);
        return await RespondAsync(run, requestId, value, principalId, cancellationToken);
    }

    private async Task<StoredInputRequest> RespondAsync(
        StoredFlowRun run,
        string requestId,
        JsonElement value,
        string principalId,
        CancellationToken cancellationToken)
    {
        var runId = run.Value.Id;
        var executionScopeRef = run.Value.Scope.ScopeRef;
        if (run.Value.Status != FlowRunStatus.WaitingForInput)
            throw new FlowValidationException("input_request_run_not_waiting", "The Flow Run is not waiting for external input.");
        var stored = await repository.GetInputRequestExactAsync(executionScopeRef, runId, requestId, cancellationToken)
            ?? throw new FlowValidationException("input_request_not_found", $"Input Request '{requestId}' was not found.");
        if (stored.Value.Status != InputRequestStatus.Pending)
            throw new InputRequestAlreadyResolvedException(requestId);
        var now = timeProvider.GetUtcNow();
        if (stored.Value.ExpiresAt <= now)
        {
            await ExpireInputAsync(run, stored, now, cancellationToken);
            throw new FlowValidationException("input_request_expired", "The Input Request has expired.");
        }
        ValidateInputResponse(stored.Value, value);
        StoredInputRequest answered;
        try
        {
            answered = await repository.UpdateInputRequestAsync(stored.Value with
            {
                Status = InputRequestStatus.Answered,
                Response = new InputResponse(now, value.Clone(), string.IsNullOrWhiteSpace(principalId) ? "local-user" : principalId)
            }, stored.ETag, cancellationToken);
        }
        catch (FlowConcurrencyException)
        {
            throw new InputRequestAlreadyResolvedException(requestId);
        }
        await EmitAsync(executionScopeRef, runId, FlowRunEventType.InputReceived, stored.Value.Source,
            JsonSerializer.SerializeToElement(new { requestId, principalId = answered.Value.Response!.PrincipalId }), cancellationToken);
        await queue.EnqueueAsync(new(runId, run.Value.Scope), cancellationToken);
        return answered;
    }

    public async Task ExpireDueInputsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        const int pageSize = 200;
        FlowRunKey? after = null;
        while (true)
        {
            var keys = await repository.ListRecoverableRunsAsync(after, pageSize, cancellationToken);
            foreach (var key in keys)
            {
                var run = await repository.GetRunExactAsync(key.ScopeRef, key.RunId, cancellationToken);
                if (run?.Value.Status != FlowRunStatus.WaitingForInput) continue;
                var pending = await repository.ListInputRequestsExactAsync(key.ScopeRef, key.RunId, InputRequestStatus.Pending, cancellationToken);
                var expired = pending.FirstOrDefault(value => value.Value.ExpiresAt <= now);
                if (expired is not null) await ExpireInputAsync(run, expired, now, cancellationToken);
            }
            if (keys.Count < pageSize) break;
            after = keys[^1];
        }
    }

    public async Task<FlowRevisionUsage> GetRevisionUsageAsync(string revisionId, CancellationToken cancellationToken)
        => await RevisionRetention().GetUsageAsync(revisionId, cancellationToken);

    public async Task<FlowRevisionUsage> ForceTerminateRevisionRunsAsync(string revisionId, CancellationToken cancellationToken)
        => await RevisionRetention().ForceTerminateAsync(revisionId, cancellationToken);

    private FlowRevisionRetentionService RevisionRetention() => new(repository, cancellations, eventSink, timeProvider, tokenUsageConsolidator);

    public async Task<StoredFlowRun> CancelAsync(string runId, FlowRunScope scope, CancellationToken cancellationToken)
    {
        var stored = await RequiredAsync(runId, scope, cancellationToken);
        if (stored.Value.Status.IsTerminal()) return stored;
        if (stored.Value.AuthorityCoordinated)
            throw new FlowValidationException("flow_authority_coordinator_required", "This Flow is controlled by its owning operation.");
        await queue.RequestCancellationAsync(new(stored.Value.Id, stored.Value.Scope), cancellationToken);
        cancellations.Cancel(new FlowRunKey(stored.Value.WorkspaceId, stored.Value.Id));
        foreach (var descendant in (await ListActiveDescendantsAsync(stored.Value, cancellationToken))
            .OrderByDescending(value => value.Value.NestingDepth))
            await CancelSingleAsync(descendant, cancellationToken);
        return await CancelSingleAsync(await RequiredAsync(runId, scope, cancellationToken), cancellationToken);
    }

    private async Task<StoredFlowRun> CancelSingleAsync(StoredFlowRun stored, CancellationToken cancellationToken)
    {
        if (stored.Value.Status.IsTerminal()) return stored;
        cancellations.Cancel(new FlowRunKey(stored.Value.Scope.ScopeRef, stored.Value.Id));
        var now = timeProvider.GetUtcNow();
        var steps = stored.Value.Steps.Select(step => step.Status is FlowStepRunStatus.NotStarted or FlowStepRunStatus.Running
            ? step with { Status = FlowStepRunStatus.Cancelled, CompletedAt = now }
            : step).ToArray();
        var value = stored.Value with
        {
            Status = FlowRunStatus.Cancelled,
            CompletedAt = now,
            Error = new FlowRunError("flow_run_cancelled", "The Flow Run was cancelled."),
            Steps = steps,
            ExecutionLeaseId = null,
            ExecutionLeaseExpiresAt = null
        };
        value = value with { TokenUsage = await tokenUsageConsolidator.FinalizeAsync(value, cancellationToken) };
        var cancelled = await repository.UpdateRunAsync(value, stored.ETag, cancellationToken);
        await TryCleanupStepArtifactsAsync(cancelled.Value, cancellationToken);
        foreach (var input in await repository.ListInputRequestsExactAsync(stored.Value.Scope.ScopeRef, stored.Value.Id, InputRequestStatus.Pending, cancellationToken))
            await repository.UpdateInputRequestAsync(input.Value with { Status = InputRequestStatus.Cancelled }, input.ETag, cancellationToken);
        await EmitAsync(stored.Value.Scope.ScopeRef, stored.Value.Id, FlowRunEventType.FlowRunCancelled, null, null, cancellationToken);
        return cancelled;
    }

    private async Task<FlowVersion> ResolveVersionAsync(
        ResourceScopeRef executionScopeRef,
        FlowId flowId,
        string? version,
        ResourceScopeRef? definitionScopeRef,
        CancellationToken cancellationToken)
    {
        if (flowDefinitions is not null)
            return await flowDefinitions.ResolveAsync(
                executionScopeRef,
                new FlowReference(flowId, version, string.IsNullOrWhiteSpace(version), flowId.Namespace, definitionScopeRef),
                flowId.Namespace,
                cancellationToken);
        var exactScopeRef = definitionScopeRef ?? executionScopeRef;
        if (!string.IsNullOrWhiteSpace(version))
            return (await repository.GetVersionExactAsync(exactScopeRef, flowId, version, cancellationToken))?.Value
                ?? throw new FlowValidationException("flow_version_not_found", $"Published Flow version '{version}' was not found.");
        var definition = await repository.GetExactAsync(exactScopeRef, flowId, cancellationToken) ?? throw new FlowNotFoundException(flowId);
        if (definition.Value.ActiveVersion is null)
            throw new FlowValidationException("flow_active_version_required", "A Flow Run requires a published active version.");
        return (await repository.GetVersionExactAsync(exactScopeRef, flowId, definition.Value.ActiveVersion, cancellationToken))?.Value
            ?? throw new FlowValidationException("flow_version_not_found", $"Published Flow version '{definition.Value.ActiveVersion}' was not found.");
    }

    private async Task ExpireInputAsync(StoredFlowRun run, StoredInputRequest input, DateTimeOffset now, CancellationToken token)
    {
        await repository.UpdateInputRequestAsync(input.Value with { Status = InputRequestStatus.Expired }, input.ETag, token);
        await EmitAsync(run.Value.Scope.ScopeRef, run.Value.Id, FlowRunEventType.InputExpired, input.Value.Source,
            JsonSerializer.SerializeToElement(new { input.Value.Id, input.Value.ExpiresAt }), token);
        await FailAsync(run.Value.Scope.ScopeRef, run.Value.Id, FlowRunStatus.TimedOut, "input_request_timed_out", "The Flow Run timed out while waiting for external input.", token);
    }
}

