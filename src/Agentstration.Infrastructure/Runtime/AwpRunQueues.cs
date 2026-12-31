using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;

namespace Agentstration.Infrastructure.Runtime;

public sealed class AwpRuntimeRunQueue(
    IRuntimeRunStore runs,
    RuntimeWorkerAssignmentService assignments) : IRuntimeRunQueue
{
    private const string MicrosoftAgentFramework = "microsoft-agent-framework";
    public async ValueTask EnqueueAsync(RuntimeRunQueueItem item, CancellationToken cancellationToken)
    {
        var run = await runs.GetExactAsync(item.Scope.ScopeRef, item.RunId, cancellationToken)
            ?? throw new RuntimeRunNotFoundException(item.RunId);
        if (run.Value.Scope != item.Scope || run.Value.Status.State.IsTerminal()) return;
        if (await assignments.GetByTargetExactAsync(item.Scope.ScopeRef, RuntimeAssignmentTargetKind.RuntimeRun,
                item.RunId, cancellationToken) is not null) return;

        var deferred = run.Value.Properties.DeferredTools.Count > 0;
        await assignments.CreateExactAsync(item.Scope.ScopeRef,
            item.Scope.TenantId == Guid.Empty ? null : item.Scope.TenantId,
            RuntimeAssignmentTargetKind.RuntimeRun, item.RunId,
            MicrosoftAgentFramework, "1.0", deferred ? RuntimeDeferredToolProtocol.MaterialVersion : RuntimeExecutionMaterialVersions.V1,
            $"runtime-run:{item.RunId}", AwpRunIdentityProof.Runtime(run.Value),
            cancellationToken, run.Value.Status.CreatedAt.AddSeconds(run.Value.Properties.Execution.TimeoutSeconds));
    }

    public async IAsyncEnumerable<RuntimeRunQueueItem> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        cancellationToken.ThrowIfCancellationRequested();
        yield break;
    }

    public async ValueTask RequestCancellationAsync(RuntimeRunQueueItem item, CancellationToken cancellationToken)
    {
        var assignment = await assignments.GetByTargetExactAsync(item.Scope.ScopeRef,
            RuntimeAssignmentTargetKind.RuntimeRun, item.RunId, cancellationToken);
        if (assignment is not null)
            await assignments.RequestCancellationExactAsync(item.Scope.ScopeRef, assignment.Value.Id, cancellationToken);
    }

}

public sealed class AwpFlowRunQueue(
    IFlowRepository runs,
    RuntimeWorkerAssignmentService assignments,
    IRuntimeAssignmentProjection projection,
    Microsoft.Extensions.Options.IOptions<FlowRunExecutionOptions> executionOptions,
    Lazy<RuntimeExecutionMaterialResolver> graphMaterials) : IFlowRunQueue
{
    private const string MicrosoftAgentFramework = "microsoft-agent-framework";
    public async ValueTask EnqueueAsync(FlowRunQueueItem item, CancellationToken cancellationToken)
    {
        var run = await runs.GetRunExactAsync(item.Scope.ScopeRef, item.RunId, cancellationToken)
            ?? throw new FlowRunNotFoundException(item.RunId);
        if (run.Value.Scope != item.Scope || run.Value.Status.IsTerminal() || run.Value.RootFlowRunId is not null) return;
        var existing = await assignments.GetByTargetExactAsync(item.Scope.ScopeRef, RuntimeAssignmentTargetKind.FlowRun,
            item.RunId, cancellationToken);
        if (existing is not null)
        {
            var terminalRunState = existing.Value.State switch
            {
                RuntimeAssignmentState.Succeeded => RuntimeRunState.Succeeded,
                RuntimeAssignmentState.Cancelled => RuntimeRunState.Cancelled,
                RuntimeAssignmentState.Failed => RuntimeRunState.Failed,
                _ => (RuntimeRunState?)null
            };
            if (existing.Value.RunDeadline is not null && terminalRunState is { } outcome)
                await projection.ProjectTerminalAsync(new(existing.Value, outcome, true,
                    existing.Value.CurrentAttempt?.ErrorMessage), cancellationToken);
            else if ((run.Value.Status == FlowRunStatus.WaitingForInput
                || run.Value.Status == FlowRunStatus.Pending && RuntimeExecutionMaterialVersions.SupportsGraphRecovery(existing.Value.ExecutionMaterialVersion))
                && existing.Value.State == RuntimeAssignmentState.Succeeded)
                await assignments.RequeueExactAsync(item.Scope.ScopeRef, existing.Value.Id, cancellationToken);
            else if (run.Value.Status == FlowRunStatus.Pending
                && RuntimeExecutionMaterialVersions.SupportsGraphRecovery(existing.Value.ExecutionMaterialVersion)
                && existing.Value.State == RuntimeAssignmentState.Failed)
                await assignments.RequeueInterruptedFlowExactAsync(item.Scope.ScopeRef, existing.Value.Id, cancellationToken);
            return;
        }

        var admission = run.Value.DefinitionSnapshot.Graph is null ? null
            : await graphMaterials.Value.PlanDeferredGraphAsync(run.Value, cancellationToken);
        var materialVersion = admission switch
        {
            { UnsupportedStep: null, OutputCorrectionSteps.Count: > 0 } => RuntimeExecutionMaterialVersions.DeferredGraphOutputCorrection,
            not null => RuntimeExecutionMaterialVersions.DeferredGraph,
            _ => await ExtendedGraphMaterialAsync(run.Value.DefinitionSnapshot, cancellationToken)
                ?? (run.Value.DefinitionSnapshot.Metadata.GetValueOrDefault(FlowMetadataKeys.DeferredTools) == "true"
                    ? RuntimeExecutionMaterialVersions.DeferredSequentialFlow
                    : run.Value.DefinitionSnapshot.Metadata.GetValueOrDefault("flow.durableGraph") == "true"
                        ? RuntimeExecutionMaterialVersions.DurableGraph
                        : run.Value.DefinitionSnapshot.Graph?.Steps.Any(step => step.Region() is not null
                            || step is FlowCallStepDefinition or RepeatFlowStepDefinition || step.ArtifactOutput is not null) == true
                            ? RuntimeExecutionMaterialVersions.CoordinatedProcesses : RuntimeExecutionMaterialVersions.V1)
        };
        var deadline = run.Value.ToolExecutionDeadline;
        if (materialVersion == RuntimeExecutionMaterialVersions.DeferredSequentialFlow
            || RuntimeExecutionMaterialVersions.IsDeferredGraph(materialVersion))
        {
            var orchestrationDeadline = run.Value.CreatedAt + executionOptions.Value.OrchestrationTimeout;
            if (deadline is null || orchestrationDeadline < deadline) deadline = orchestrationDeadline;
        }
        await assignments.CreateExactAsync(item.Scope.ScopeRef,
            item.Scope.TenantId == Guid.Empty ? null : item.Scope.TenantId,
            RuntimeAssignmentTargetKind.FlowRun, item.RunId,
            MicrosoftAgentFramework, "1.0", materialVersion,
            $"flow-run:{item.RunId}", AwpRunIdentityProof.Flow(run.Value),
            cancellationToken, deadline, run.Value.ToolInvocationOwner, admission);
    }

    private async Task<string?> ExtendedGraphMaterialAsync(FlowVersion root, CancellationToken ct)
    {
        if (root.Graph is null) return null;
        var pending = new Queue<(FlowVersion Version, int Depth)>();
        var inspected = new HashSet<(ResourceScopeRef Scope, FlowId Id, string Version)>();
        pending.Enqueue((root, 0));
        inspected.Add((root.ScopeRef, root.FlowId, root.Version));
        var withCollections = false;
        var withConstraints = false;
        while (pending.TryDequeue(out var current))
        {
            var graph = current.Version.Graph;
            if (graph is null) continue;
            if (graph.HasOutputContractConstraint()) return RuntimeExecutionMaterialVersions.OutputContractConstraints;
            withConstraints |= graph.HasAgentConstraints();
            withCollections |= graph.HasCollectionSources();
            if (current.Depth == executionOptions.Value.MaximumNestingDepth) continue;

            foreach (var target in ChildFlows(graph))
            {
                var scope = target.ScopeRef ?? current.Version.ScopeRef;
                var id = target.Resolve(current.Version.FlowId.Namespace);
                var version = target.VersionStrategy == FlowCallVersionStrategy.Exact
                    ? target.Version : (await runs.GetExactAsync(scope, id, ct))?.Value.ActiveVersion;
                if (version is null || !inspected.Add((scope, id, version))) continue;
                if (inspected.Count > executionOptions.Value.MaximumDescendantRuns)
                    return RuntimeExecutionMaterialVersions.OutputContractConstraints;
                if (await runs.GetVersionExactAsync(scope, id, version, ct) is { } stored)
                    pending.Enqueue((stored.Value, current.Depth + 1));
            }
        }
        if (withConstraints) return RuntimeExecutionMaterialVersions.AgentConstraints;
        return withCollections ? RuntimeExecutionMaterialVersions.CollectionSources : null;
    }

    private static IEnumerable<FlowCallReference> ChildFlows(FlowGraphDefinition graph)
    {
        foreach (var step in graph.Steps)
        {
            if (step is FlowCallStepDefinition call) yield return call.Flow;
            if (step is RepeatFlowStepDefinition repeat) yield return repeat.Flow;
            if (step.ArtifactOutput?.StorageFlow is { } storage) yield return storage;
        }
    }

    public async ValueTask<FlowRunError?> RequestCancellationAsync(FlowRunQueueItem item, CancellationToken cancellationToken)
    {
        var run = await runs.GetRunExactAsync(item.Scope.ScopeRef, item.RunId, cancellationToken);
        if (run is null) return null;
        var rootRunId = run.Value.RootFlowRunId ?? run.Value.Id;
        var assignment = await assignments.GetByTargetExactAsync(item.Scope.ScopeRef,
            RuntimeAssignmentTargetKind.FlowRun, rootRunId, cancellationToken);
        if (assignment is null) return null;

        var fenced = await assignments.RequestCancellationExactAsync(item.Scope.ScopeRef, assignment.Value.Id, cancellationToken);
        if (item.RunId != fenced.Value.TargetRunId
            || fenced.Value.DeferredBatch?.Calls is not [
            {
                GraphToolStep: { } step, ExecutionId: { } attempt,
                OutcomeCode: "deferred_tool_outcome_uncertain"
            } effect])
            return null;

        return new FlowRunError("deferred_tool_outcome_uncertain", "The Tool outcome could not be confirmed.")
        {
            Origin = new(item.RunId, step),
            InvocationId = effect.Id,
            AttemptId = attempt
        };
    }

}

internal static class AwpRunIdentityProof
{
    public static string Runtime(RuntimeRun run) => Digest(JsonSerializer.SerializeToUtf8Bytes(new
    {
        run.Scope.ScopeRef,
        run.Id,
        run.Properties.Agent,
        run.Properties.VerifiedOrigin
    }));

    public static string Flow(FlowRun run) => Digest(JsonSerializer.SerializeToUtf8Bytes(new
    {
        run.Scope.ScopeRef,
        run.Id,
        run.FlowId,
        run.FlowVersion,
        Definition = run.DefinitionHash ?? Digest(JsonSerializer.SerializeToUtf8Bytes(run.DefinitionSnapshot)),
        run.VerifiedOrigin
    }));

    private static string Digest(byte[] bytes) => $"sha256:{Convert.ToHexStringLower(SHA256.HashData(bytes))}";
}
