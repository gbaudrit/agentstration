using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed class RuntimeRunService(
    IRuntimeRunStore runs,
    IRuntimeRunQueue queue,
    IRuntimeRunExecutionScope executionScopes,
    IAgentRuntimePreparationService preparation,
    IRuntimeAgentResolver agents,
    IRuntimeAgentAccessValidator agentAccess,
    RuntimeRunStateManager stateManager,
    TimeProvider timeProvider,
    IRuntimeExecutionMaterialResolver? materials = null,
    RuntimeReferenceDelivery? referenceDelivery = null,
    RuntimeOutputPipeline? outputPipeline = null,
    IModelInputOverrideAdmission? overrideAdmission = null)
{
    public static readonly ActivitySource ActivitySource = new("Agentstration.Runtime");

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await runs.InitializeAsync(cancellationToken);
        const int pageSize = 200;
        for (var skip = 0; ; skip += pageSize)
        {
            var page = await runs.ListRecoverableAsync(skip, pageSize, cancellationToken);
            foreach (var key in page)
            {
                var run = await runs.GetExactAsync(key.ScopeRef, key.RunId, cancellationToken)
                    ?? throw new RuntimeRunNotFoundException(key.RunId);
                await queue.EnqueueAsync(new RuntimeRunQueueItem(run.Value.Scope, key.RunId), cancellationToken);
            }
            if (page.Count < pageSize) break;
        }
    }

    public ValueTask AuthorizeAsync(RuntimeRunScope scope, CancellationToken cancellationToken) =>
        executionScopes.ValidateAsync(scope, cancellationToken);

    public ValueTask AuthorizeReadAsync(RuntimeRunScope scope, CancellationToken cancellationToken) =>
        executionScopes.ValidateReadAsync(scope, cancellationToken);

    public async Task<StoredRuntimeRun> PresentResponseAsync(StoredRuntimeRun stored, RuntimeRunScope reader,
        CancellationToken cancellationToken)
    {
        var run = stored.Value;
        if (referenceDelivery is null || run.Status.Response is not { } response || !RuntimeReferenceDelivery.MayContainMarker(response))
            return stored;
        if (run.Properties.BufferReferenceResponse && run.Scope.PrincipalId != reader.PrincipalId)
            return stored with { Value = run with { Status = run.Status with { Response = null } } };
        string? visible;
        if (run.Properties.BufferReferenceResponse)
        {
            var candidate = ReadStructuredResponse(response) ?? JsonSerializer.SerializeToElement(response);
            var json = await referenceDelivery.RenderContractAsync(candidate, run.ExecutionScopeRef,
                RuntimeAssignmentTargetKind.RuntimeRun, run.Id, run.Scope.PrincipalId, reader.PrincipalId,
                token => AuthorizeReadAsync(reader, token), cancellationToken);
            visible = json is { ValueKind: JsonValueKind.String } scalar ? scalar.GetString() : json?.GetRawText();
        }
        else
        {
            var output = referenceDelivery.Open(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun,
                run.Id, run.Scope.PrincipalId, reader.PrincipalId, token => AuthorizeReadAsync(reader, token));
            visible = await output.ReadAsync(response, final: true, cancellationToken);
        }
        return stored with { Value = run with { Status = run.Status with { Response = visible } } };
    }

    private static JsonElement? ReadStructuredResponse(string response)
    {
        try
        {
            var value = JsonSerializer.Deserialize<JsonElement>(response);
            return value.ValueKind is JsonValueKind.Array or JsonValueKind.Object ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async IAsyncEnumerable<RuntimeRunEvent> ObserveResponseAsync(StoredRuntimeRun stored, RuntimeRunScope reader,
        long afterSequence, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var run = stored.Value;
        var output = referenceDelivery?.Open(run.ExecutionScopeRef, RuntimeAssignmentTargetKind.RuntimeRun,
            run.Id, run.Scope.PrincipalId, reader.PrincipalId, token => AuthorizeReadAsync(reader, token));
        // Replay the symbolic deltas to reconstruct the parser state on reconnect.
        // Sequence numbers belong to the durable events, including empty deltas.
        await foreach (var item in ObserveExactAsync(run.ExecutionScopeRef, run.Id, output is null ? afterSequence : 0, cancellationToken))
        {
            if (run.Properties.RequiresFullResponse && item.Kind == RuntimeRunEventKind.ResponseDelta)
            {
                if (item.Sequence > afterSequence) yield return item with { Content = null };
            }
            else if (run.Properties.RequiresFullResponse && item.Sequence > afterSequence
                && item.Kind == RuntimeRunEventKind.RunCompleted && item.State == RuntimeRunState.Succeeded)
            {
                var final = await GetExactAsync(run.ExecutionScopeRef, run.Id, cancellationToken);
                var visible = final is null ? null : await PresentResponseAsync(final, reader, cancellationToken);
                yield return item with { ResponseTail = visible?.Value.Status.Response };
            }
            else if (output is not null && item.Kind == RuntimeRunEventKind.ResponseDelta && item.Content is { } content)
            {
                var delivered = await output.ReadAsync(content, final: false, cancellationToken);
                if (item.Sequence > afterSequence)
                    yield return item with { Content = delivered };
            }
            else if (item.Sequence > afterSequence)
            {
                if (output is not null && item.Kind == RuntimeRunEventKind.RunCompleted && item.State == RuntimeRunState.Succeeded)
                {
                    var tail = await output.ReadAsync("", final: true, cancellationToken);
                    yield return tail.Length == 0 ? item : item with { ResponseTail = tail };
                }
                else
                {
                    yield return item;
                }
            }
        }
    }

    public async Task<StoredRuntimeRun> CreateAsync(
        RuntimeRunScope scope,
        RuntimeAgentReference agentReference,
        RuntimeRunInput input,
        RuntimeExecutionOptions execution,
        RuntimeRunOrigin origin,
        string initiator,
        CancellationToken cancellationToken,
        string? retryOfRunId = null, ExecutionOriginEvidence? verifiedOrigin = null)
        => await CreateCoreAsync(scope, agentReference, input, execution, origin, initiator, retryOfRunId, verifiedOrigin, cancellationToken);

    private async Task<StoredRuntimeRun> CreateCoreAsync(RuntimeRunScope scope, RuntimeAgentReference agentReference,
        RuntimeRunInput input, RuntimeExecutionOptions execution, RuntimeRunOrigin origin, string initiator,
        string? retryOfRunId, ExecutionOriginEvidence? inherited, CancellationToken cancellationToken)
    {
        Validate(agentReference, input, execution, initiator);
        try { _ = scope.Exact; }
        catch (ArgumentException exception) { throw new RuntimeRunValidationException("execution_scope_invalid", exception.Message); }
        ResolvedRuntimeAgent resolved;
        IReadOnlyList<RuntimeToolReference> deferredTools = [];
        try
        {
            await executionScopes.ValidateAsync(scope, cancellationToken);
            if (execution.ModelInputOverrides?.HasExclusions == true)
            {
                if (overrideAdmission is null)
                    throw new ModelInputOverrideException("model_input_override_denied", "Processor overrides are unavailable.");
                execution = execution with
                {
                    ModelInputOverrides = await overrideAdmission.AdmitAsync(execution.ModelInputOverrides, scope.Exact,
                        scope.AccessScopeRef, scope.Delegation is not null, cancellationToken)
                };
            }
            else execution = execution with { ModelInputOverrides = null };
            using var requestScope = executionScopes.Enter(scope);
            if (!agentReference.HasExactIdentity)
                _ = await preparation.PrepareAsync(agentReference.Namespace, agentReference.ResourceId,
                    agentReference.ScopeRef, agentReference.Version, cancellationToken);
            resolved = await agents.ResolveAsync(agentReference, cancellationToken);
            await agentAccess.ValidateUseAsync(resolved, scope.AccessScopeRef, cancellationToken);
            if (materials is not null)
                deferredTools = await materials.ResolveDeferredToolsAsync(resolved, cancellationToken);
        }
        catch (RuntimeAgentResolutionException exception) { throw new RuntimeRunValidationException(exception.Code, exception.Message); }
        catch (RuntimeExecutionMaterialException exception) { throw new RuntimeRunValidationException(exception.Code, exception.Message); }

        var admittedAgent = new RuntimeAgentReference(resolved.AgentName, resolved.Generation)
        {
            Namespace = resolved.AgentNamespace,
            ScopeRef = resolved.AgentScopeRef,
            ResourceUid = resolved.AgentId,
            RevisionUid = resolved.RevisionUid,
            DefinitionHash = resolved.Definition.DefinitionHash,
            Deployment = resolved.Deployment
        };
        if (!admittedAgent.HasExactIdentity || agentReference.HasExactIdentity && admittedAgent != agentReference)
            throw new RuntimeRunValidationException("runtime_agent_identity_unavailable", "The exact Agent revision cannot be admitted for this Run.");

        var name = $"run-{Guid.NewGuid():N}";
        var verified = (inherited is null ? ExecutionOriginEvidence.User(scope.PrincipalId, name, LogicalContextKind.RuntimeRun)
            : retryOfRunId is null ? inherited.WithCurrentContext(LogicalContextKind.RuntimeRun, name) : inherited)
            with
        { Delegation = scope.Delegation };
        if (!verified.IsValid)
            throw new RuntimeRunValidationException("runtime_origin_invalid", "The execution requires a verified origin.");
        var now = timeProvider.GetUtcNow();
        var run = new RuntimeRun
        {
            WorkspaceId = scope.WorkspaceId,
            Scope = scope with { Delegation = null },
            Id = name,
            Name = name,
            Properties = new RuntimeRunProperties
            {
                Agent = admittedAgent,
                Input = input,
                Execution = execution,
                FullResponseProcessorIds = outputPipeline?.Plan(RuntimeAssignmentTargetKind.RuntimeRun),
                BufferReferenceResponse = resolved.Definition.OutputSchema is not null || resolved.Definition.OutputContract is not null,
                DeferredTools = deferredTools,
                Origin = origin,
                Initiator = initiator,
                VerifiedOrigin = verified,
                RetryOfRunId = retryOfRunId,
                Scope = scope with { Delegation = null }
            },
            Status = new RuntimeRunStatus
            {
                State = RuntimeRunState.Pending,
                CreatedAt = now,
                ModelProfile = resolved.ModelProfileName
            }
        };
        var stored = await runs.CreateAsync(run, cancellationToken);
        await stateManager.AppendEventAsync(scope.ScopeRef, stored.Value.Id, RuntimeRunEventKind.RunCreated, "Run created", state: RuntimeRunState.Pending, cancellationToken: cancellationToken);
        await queue.EnqueueAsync(new RuntimeRunQueueItem(stored.Value.Scope, stored.Value.Id), cancellationToken);
        return stored;
    }

    public async Task<StoredRuntimeRun> RetryAsync(RuntimeRunScope scope, string runId, CancellationToken cancellationToken)
    {
        await executionScopes.ValidateAsync(scope, cancellationToken);
        var source = await GetRequiredAsync(scope.ScopeRef, runId, cancellationToken);
        var evidence = source.Value.Properties.VerifiedOrigin
            ?? throw new RuntimeRunValidationException("runtime_origin_required", "The original execution origin is unavailable.");
        if (!source.Value.Properties.Agent.HasExactIdentity)
            throw new RuntimeRunValidationException("runtime_agent_identity_unavailable", "The original Run has no exact Agent revision.");
        await executionScopes.ValidateReadAsync(scope, cancellationToken);
        if (source.Value.Scope.PrincipalId != scope.PrincipalId || source.Value.Scope.AccessScopeRef != scope.AccessScopeRef
            || !SameDelegation(evidence.Delegation, scope.Delegation))
            throw new RuntimeRunValidationException("runtime_retry_denied", "The caller does not have the originating execution authority.");
        return await CreateCoreAsync(
            scope,
            source.Value.Properties.Agent,
            source.Value.Properties.Input,
            source.Value.Properties.Execution,
            source.Value.Properties.Origin,
            scope.PrincipalId.ToString("D"),
            retryOfRunId: source.Value.Id, inherited: evidence, cancellationToken);
    }

    private static bool SameDelegation(ExecutionDelegationEvidence? original, ExecutionDelegationEvidence? current) =>
        original is null ? current is null : current is not null && original.TokenUid == current.TokenUid
            && original.WorkspaceUid == current.WorkspaceUid
            && original.PermissionCeiling.ToHashSet(StringComparer.Ordinal).SetEquals(current.PermissionCeiling);

    public Task<StoredRuntimeRun?> GetAsync(WorkspaceId workspaceId, string runId, CancellationToken cancellationToken) => runs.GetAsync(workspaceId, runId, cancellationToken);

    public Task<StoredRuntimeRun?> GetExactAsync(ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken) => runs.GetExactAsync(scopeRef, runId, cancellationToken);

    public Task<IReadOnlyList<StoredRuntimeRun>> ListAsync(WorkspaceId workspaceId, string? agentResourceId, int skip, int take, CancellationToken cancellationToken) =>
        runs.ListAsync(workspaceId, agentResourceId, skip, take, cancellationToken);

    public Task<IReadOnlyList<StoredRuntimeRun>> ListExactAsync(ResourceScopeRef scopeRef, string? agentResourceId, int skip, int take, CancellationToken cancellationToken) =>
        runs.ListExactAsync(scopeRef, agentResourceId, skip, take, cancellationToken);

    public async Task<IReadOnlyList<StoredRuntimeRun>> ListByIdentityAsync(RuntimeRunScope scope, RuntimeRunIdentityQuery query, CancellationToken ct)
    {
        if (scope.ScopeRef != query.ExecutionScope) throw new RuntimeRunValidationException("execution_scope_not_authorized", "The execution scope does not match.");
        await AuthorizeReadAsync(scope, ct);
        return await runs.ListByIdentityAsync(query, ct);
    }

    public async Task DeleteAsync(WorkspaceId workspaceId, string runId, string expectedETag, CancellationToken cancellationToken)
        => await DeleteExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, expectedETag, cancellationToken);

    public async Task DeleteExactAsync(ResourceScopeRef scopeRef, string runId, string expectedETag, CancellationToken cancellationToken)
    {
        var stored = await GetRequiredAsync(scopeRef, runId, cancellationToken);
        if (!stored.Value.Status.State.IsTerminal()) throw new RuntimeRunNotTerminalException(runId, stored.Value.Status.State);
        await runs.DeleteExactAsync(scopeRef, runId, expectedETag, cancellationToken);
    }

    public async Task<AgentRuntimeReadiness> GetReadinessAsync(string agentResourceId, long generation, CancellationToken cancellationToken)
        => await GetReadinessAsync(ResourceNamespace.Default, agentResourceId, generation, cancellationToken);

    public async Task<AgentRuntimeReadiness> GetReadinessAsync(ResourceNamespace @namespace, string agentResourceId, long generation, CancellationToken cancellationToken)
        => await GetReadinessAsync(@namespace, agentResourceId, null, generation, cancellationToken);

    public async Task<AgentRuntimeReadiness> GetReadinessAsync(ResourceNamespace @namespace, string agentResourceId, ResourceScopeRef? scopeRef, long generation, CancellationToken cancellationToken)
    {
        try
        {
            var resolved = await agents.ResolveAsync(new RuntimeAgentReference(agentResourceId, generation) { Namespace = @namespace, ScopeRef = scopeRef }, cancellationToken);
            var ready = resolved.Ready;
            return new AgentRuntimeReadiness(
                agentResourceId,
                generation,
                ready,
                ready ? "Ready" : resolved.State,
                string.IsNullOrWhiteSpace(resolved.DeploymentId) ? null : resolved.DeploymentId,
                resolved.RevisionId,
                ready ? null : resolved.Error ?? $"Agent revision is {resolved.State}.",
                resolved.RuntimeProfileName,
                resolved.ModelProfileName);
        }
        catch (RuntimeAgentResolutionException exception)
        {
            return new AgentRuntimeReadiness(agentResourceId, generation, false, exception.Code, null, null, exception.Message);
        }
    }

    public async Task<StoredRuntimeRun> CancelAsync(WorkspaceId workspaceId, string runId, CancellationToken cancellationToken)
        => await CancelExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, cancellationToken);

    public async Task<StoredRuntimeRun> CancelExactAsync(ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken)
    {
        var stored = await GetRequiredAsync(scopeRef, runId, cancellationToken);
        if (stored.Value.Status.State.IsTerminal()) return stored;
        await queue.RequestCancellationAsync(new RuntimeRunQueueItem(stored.Value.Scope, runId), cancellationToken);
        StoredRuntimeRun cancelled;
        try
        {
            cancelled = await stateManager.TransitionAsync(stored, RuntimeRunState.Cancelled, null, "Cancelled by the caller.", cancellationToken);
        }
        catch (RuntimeRunConcurrencyException)
        {
            var current = await GetRequiredAsync(scopeRef, runId, cancellationToken);
            if (!current.Value.Status.State.IsTerminal()) throw;
            return current;
        }
        await stateManager.AppendEventAsync(scopeRef, runId, RuntimeRunEventKind.StatusChanged, "Run cancelled", state: RuntimeRunState.Cancelled, cancellationToken: cancellationToken);
        await stateManager.AppendEventAsync(scopeRef, runId, RuntimeRunEventKind.RunCompleted, "Run cancelled", state: RuntimeRunState.Cancelled, cancellationToken: cancellationToken);
        return cancelled;
    }

    public async IAsyncEnumerable<RuntimeRunEvent> ObserveAsync(
        WorkspaceId workspaceId,
        string runId,
        long afterSequence,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var runEvent in ObserveExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, afterSequence, cancellationToken))
            yield return runEvent;
    }

    public async IAsyncEnumerable<RuntimeRunEvent> ObserveExactAsync(
        ResourceScopeRef scopeRef,
        string runId,
        long afterSequence,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var cursor = afterSequence;
        var sawCompletion = false;
        // Cancellation and failure publish the status before the final journal entries.
        // Bound retries for old runs and for cursors already past RunCompleted.
        const int maxEmptyRetries = 5;
        var emptyRetries = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            // Only an empty page read after observing completion can finish the stream.
            // A model or Tool event may be committed between two store reads.
            var current = await GetRequiredAsync(scopeRef, runId, cancellationToken);
            var events = await runs.ListEventsExactAsync(scopeRef, runId, cursor, cancellationToken);
            foreach (var runEvent in events)
            {
                cursor = runEvent.Sequence;
                sawCompletion |= runEvent.Kind == RuntimeRunEventKind.RunCompleted;
                yield return runEvent;
            }
            if (current.Value.Status.State.IsTerminal())
            {
                if (events.Count > 0) continue;
                if (sawCompletion || current.Value.Status.State == RuntimeRunState.Succeeded || emptyRetries >= maxEmptyRetries)
                    yield break;
                emptyRetries++;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(200), timeProvider, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<RuntimeRunEvent>> ListEventsAsync(
        WorkspaceId workspaceId,
        string runId,
        long afterSequence,
        CancellationToken cancellationToken) =>
        await ListEventsExactAsync(ResourceScopeRef.Workspace(workspaceId.Value), runId, afterSequence, cancellationToken);

    public async Task<IReadOnlyList<RuntimeRunEvent>> ListEventsExactAsync(
        ResourceScopeRef scopeRef,
        string runId,
        long afterSequence,
        CancellationToken cancellationToken)
    {
        _ = await GetRequiredAsync(scopeRef, runId, cancellationToken);
        return await runs.ListEventsExactAsync(scopeRef, runId, Math.Max(0, afterSequence), cancellationToken);
    }

    private async Task<StoredRuntimeRun> GetRequiredAsync(ResourceScopeRef scopeRef, string runId, CancellationToken cancellationToken) =>
        await runs.GetExactAsync(scopeRef, runId, cancellationToken) ?? throw new RuntimeRunNotFoundException(runId);

    private static void Validate(RuntimeAgentReference agent, RuntimeRunInput input, RuntimeExecutionOptions execution, string initiator)
    {
        if (string.IsNullOrWhiteSpace(agent.ResourceId))
            throw new RuntimeRunValidationException("agent_reference_invalid", "The run must reference an Agent by name.");
        if (agent.Version < 1) throw new RuntimeRunValidationException("agent_version_invalid", "Agent version must be positive.");
        if (input.Messages.Count == 0 || !input.Messages.Any(message => message.Role == RuntimeMessageRole.User && !string.IsNullOrWhiteSpace(message.Content)))
            throw new RuntimeRunValidationException("input_required", "At least one non-empty user message is required.");
        if (execution.Mode != RuntimeExecutionMode.Interactive) throw new RuntimeRunValidationException("execution_mode_unsupported", "Only interactive execution is currently supported.");
        if (execution.TimeoutSeconds is < 1 or > 600) throw new RuntimeRunValidationException("timeout_invalid", "Timeout must be between 1 and 600 seconds.");
        _ = ParseExecutionOptions(execution);
        ArgumentException.ThrowIfNullOrWhiteSpace(initiator);
    }

    private static ModelExecutionOptions ParseExecutionOptions(RuntimeExecutionOptions execution)
    {
        float? temperature = null;
        int? maxOutputTokens = null;
        foreach (var parameter in execution.Parameters)
        {
            if (string.Equals(parameter.Key, "temperature", StringComparison.OrdinalIgnoreCase))
            {
                if (!parameter.Value.TryGetSingle(out var value) || value is < 0 or > 2)
                    throw new RuntimeRunValidationException("temperature_invalid", "Temperature must be a number between 0 and 2.");
                temperature = value;
            }
            else if (string.Equals(parameter.Key, "maxOutputTokens", StringComparison.OrdinalIgnoreCase))
            {
                if (!parameter.Value.TryGetInt32(out var value) || value <= 0)
                    throw new RuntimeRunValidationException("max_output_tokens_invalid", "MaxOutputTokens must be a positive integer.");
                maxOutputTokens = value;
            }
            else
            {
                throw new RuntimeRunValidationException("runtime_parameter_unsupported", $"Runtime parameter '{parameter.Key}' is not supported.");
            }
        }
        return new ModelExecutionOptions(temperature, maxOutputTokens);
    }
}
