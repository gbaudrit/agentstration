using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed partial class FlowRunService
{
    /// <summary>
    /// Retrieves a Flow Run for trusted system and runtime processing. User-facing callers must use the
    /// <see cref="GetAsync(string, FlowRunScope, CancellationToken)"/> overload so the complete durable scope is enforced.
    /// </summary>
    public Task<StoredFlowRun?> GetAsync(WorkspaceId workspaceId, string runId, CancellationToken cancellationToken) => repository.GetRunAsync(workspaceId, runId, cancellationToken);

    public Task<StoredFlowRun?> GetExactAsync(ResourceScopeRef executionScopeRef, string runId, CancellationToken cancellationToken) =>
        repository.GetRunExactAsync(executionScopeRef, runId, cancellationToken);

    public async Task<StoredFlowRun?> GetAsync(string runId, FlowRunScope scope, CancellationToken cancellationToken)
    {
        return await repository.GetRunAsync(scope, runId, cancellationToken);
    }

    public Task<FlowRunPage> ListByAgentBindingAsync(FlowRunAgentBindingQuery query, CancellationToken ct) => repository.ListRunsByAgentBindingAsync(query, ct);

    public Task<FlowRunPage> ListByIdentityAsync(FlowRunIdentityQuery query, CancellationToken ct) => repository.ListRunsByIdentityAsync(query, ct);

    public Task<FlowRunPage> ListAsync(FlowId? flowId, FlowRunStatus? status, int skip, int take, FlowRunScope scope, CancellationToken cancellationToken) =>
        repository.ListRunsAsync(scope, flowId, status, skip, take, cancellationToken);

    public async Task DeleteAsync(string runId, string expectedETag, FlowRunScope scope, CancellationToken cancellationToken)
    {
        var stored = await RequiredAsync(runId, scope, cancellationToken);
        if (!stored.Value.Status.IsTerminal()) throw new FlowRunNotTerminalException(runId, stored.Value.Status);
        foreach (var guard in runDeletionGuards)
            await guard.ValidateDeleteAsync(scope.ScopeRef, runId, cancellationToken);
        await repository.DeleteRunExactAsync(scope.ScopeRef, runId, expectedETag, cancellationToken);
        if (outputPresentation is not null)
            await outputPresentation.DeleteAsync(stored.Value, cancellationToken);
    }

    public async Task<IReadOnlyList<StoredInputRequest>> ListInputsAsync(
        string runId,
        InputRequestStatus? status,
        FlowRunScope scope,
        CancellationToken cancellationToken)
    {
        _ = await RequiredAsync(runId, scope, cancellationToken);
        return await repository.ListInputRequestsExactAsync(scope.ScopeRef, runId, status, cancellationToken);
    }

    public async Task<StoredInputRequest?> GetInputAsync(
        string runId,
        string requestId,
        FlowRunScope scope,
        CancellationToken cancellationToken)
    {
        _ = await RequiredAsync(runId, scope, cancellationToken);
        return await repository.GetInputRequestExactAsync(scope.ScopeRef, runId, requestId, cancellationToken);
    }

    public async IAsyncEnumerable<FlowRun> ObserveAsync(string runId, FlowRunScope scope, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? etag = null;
        while (!cancellationToken.IsCancellationRequested)
        {
            var stored = await RequiredAsync(runId, scope, cancellationToken);
            if (!string.Equals(etag, stored.ETag, StringComparison.Ordinal))
            {
                etag = stored.ETag;
                yield return stored.Value;
            }
            if (stored.Value.Status.IsTerminal()) yield break;
            await Task.Delay(TimeSpan.FromMilliseconds(300), timeProvider, cancellationToken);
        }
    }

    public async Task<IReadOnlyList<FlowRunEvent>> ListEventsAsync(FlowRunScope scope, string runId, long afterSequence, CancellationToken cancellationToken)
    {
        _ = await RequiredAsync(runId, scope, cancellationToken);
        return await repository.ListRunEventsExactAsync(scope.ScopeRef, runId, afterSequence, cancellationToken);
    }

    private async Task<StoredFlowRun> RequiredAsync(WorkspaceId workspaceId, string id, CancellationToken token) => await repository.GetRunAsync(workspaceId, id, token) ?? throw new FlowRunNotFoundException(id);

    private async Task<StoredFlowRun> RequiredExactAsync(ResourceScopeRef executionScopeRef, string id, CancellationToken token) =>
        await repository.GetRunExactAsync(executionScopeRef, id, token) ?? throw new FlowRunNotFoundException(id);

    private async Task<StoredFlowRun> RequiredAsync(string id, FlowRunScope scope, CancellationToken token) =>
        await GetAsync(id, scope, token) ?? throw new FlowRunNotFoundException(id);

}

