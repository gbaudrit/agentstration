using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

public sealed partial class FlowRunService
{
    /// <summary>Explicitly resume a failed durable graph using its successful step checkpoints and immutable definition.</summary>
    public async Task<StoredFlowRun> ResumePublicationAsync(string runId, FlowRunScope scope, CancellationToken token)
    {
        var stored = await RequiredAsync(runId, scope, token);
        var run = stored.Value;
        if (run.Status != FlowRunStatus.Failed || run.DefinitionSnapshot.Metadata.GetValueOrDefault("flow.durableGraph") != "true"
            || run.Steps.SingleOrDefault(step => step.StepName == "transformations")?.Status != FlowStepRunStatus.Succeeded
                && run.Error?.Code is not ("worker_lost" or "worker_execution_failed"))
            throw new FlowValidationException("flow_publication_resume_refused", "Only a failed publication can resume its accepted graph.");
        return await RecoverGraphAsync(stored, "publicationRetry", false, token);
    }

    /// <summary>Resume an interrupted checkpointed Flow under its original initiator.</summary>
    public async Task<StoredFlowRun> ResumeCollectionAsync(string runId, FlowRunScope scope, CancellationToken token)
    {
        var stored = await RequiredAsync(runId, scope, token);
        var run = stored.Value;
        if (run.Scope.PrincipalId != scope.PrincipalId || run.Scope.AccessScopeRef != scope.AccessScopeRef)
            throw new FlowRunNotFoundException(runId);
        var graph = run.DefinitionSnapshot.Graph;
        var hasCollection = graph.HasCollectionSources();
        var hasConstraints = graph?.Steps.OfType<AgentFlowStepDefinition>().Any(step => step.Constraints is { Count: > 0 }) ?? false;
        if (run.ParentFlowRunId is not null || run.Status != FlowRunStatus.Failed
            || !(hasCollection || hasConstraints) || !WasInterrupted(run))
            throw new FlowValidationException("flow_checkpoint_resume_refused", "Only an interrupted root Flow with durable collection or Agent checkpoints can resume.");
        return await RecoverGraphAsync(stored, hasCollection ? "collectionResume" : "agentConstraintResume", true, token);
    }

    private async Task<StoredFlowRun> RecoverGraphAsync(StoredFlowRun stored, string reason, bool interruptedOnly, CancellationToken token)
    {
        var run = stored.Value;
        var pending = new Queue<string>(Children(run));
        var visited = new HashSet<string>(StringComparer.Ordinal) { run.Id };
        while (pending.TryDequeue(out var childId))
        {
            if (!visited.Add(childId)) continue;
            var child = await repository.GetRunExactAsync(run.Scope.ScopeRef, childId, token);
            if (child is null) continue;
            if (child.Value.RootFlowRunId != run.Id)
                throw new FlowValidationException("flow_root_composition_conflict", "Recovery requires children of the accepted root.");
            foreach (var nested in Children(child.Value)) pending.Enqueue(nested);
            var interruptedChild = child.Value.Status == FlowRunStatus.Failed && (!interruptedOnly || WasInterrupted(child.Value))
                || interruptedOnly && child.Value.Status == FlowRunStatus.Cancelled && child.Value.Output is null;
            if (interruptedChild)
                await repository.UpdateRunAsync(ResumeCheckpoint(child.Value, interruptedOnly), child.ETag, token);
        }
        var resumed = await SaveAsync(stored, ResumeCheckpoint(run, interruptedOnly), token);
        await EmitAsync(run.Scope.ScopeRef, run.Id, FlowRunEventType.FlowRunResumed, null,
            JsonSerializer.SerializeToElement(new { reason }), token);
        await queue.EnqueueAsync(new(run.Id, run.Scope), token);
        return resumed;
    }

    private static IEnumerable<string> Children(FlowRun run) => (run.ReservedDescendantRunIds ?? [])
        .Concat(run.Steps.SelectMany(step => step.ChildFlowRunIds))
        .Concat(run.Steps.Where(step => step.ChildFlowRunId is not null).Select(step => step.ChildFlowRunId!));

    private static bool WasInterrupted(FlowRun run) =>
        run.Error?.Code is "worker_lost" or "worker_execution_failed";

    private static FlowRun ResumeCheckpoint(FlowRun run, bool resetCancelled) => run with
    {
        Status = FlowRunStatus.Pending,
        CompletedAt = null,
        Error = null,
        Output = null,
        OutputName = null,
        OutputOutcome = null,
        ExecutionLeaseId = null,
        ExecutionLeaseExpiresAt = null,
        Steps = run.Steps.Select(step => step.Status is FlowStepRunStatus.Failed or FlowStepRunStatus.Skipped
            || resetCancelled && step.Status == FlowStepRunStatus.Cancelled || step.StepType == "output"
            ? step with { Status = FlowStepRunStatus.NotStarted, CompletedAt = null, Error = null, Output = null, SelectedTransition = null } : step).ToArray()
    };
}
