using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.MicrosoftAgentFramework;

namespace Agentstration.Runtime.Worker.MicrosoftAgentFramework;

internal sealed partial class AwpAssignmentExecutor
{
    private sealed record GraphContinuation(string Step, string RunId, string DefinitionHash,
        string? RevisionId, JsonElement? AgentSession, JsonElement? Arguments);

    private static AwpExecutionNotSupportedException InvalidGraphContinuation() =>
        new("flow_checkpoint_invalid", "The suspended Graph step no longer matches the execution material.");

    private static async Task<GraphContinuation?> ReadGraphContinuationAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, CancellationToken token)
    {
        if (material.DeferredResume is not { } resume) return null;
        var checkpoint = await session.Client.GetCheckpointAsync(new(session.Context, resume.CheckpointId), token);
        if (checkpoint.SchemaVersion != RuntimeDeferredToolProtocol.GraphCheckpointSchema
            || checkpoint.CompatibilityKey != material.Digest
            || checkpoint.Payload.Deserialize<GraphContinuation>(JsonOptions) is not { } state
            || state.RunId != material.RunId || state.DefinitionHash != material.FlowDefinitionHash
            || string.IsNullOrEmpty(state.Step) || resume.Results.Count == 0)
            throw InvalidGraphContinuation();
        return state;
    }

    private static AgentDeferredToolSession? GraphSession(AwpRootFlowExecutionMaterial material,
        AwpExecutionAgentMaterial agent, GraphContinuation? saved)
    {
        if (saved is null) return agent.DeferredToolIds.Count == 0 ? null : new(agent.DeferredToolIds);
        if (saved.RevisionId != agent.RevisionId || saved.AgentSession is not { ValueKind: JsonValueKind.Object } checkpoint
            || saved.Arguments is not null || agent.DeferredToolIds.Count == 0)
            throw InvalidGraphContinuation();
        return new(agent.DeferredToolIds)
        {
            Session = checkpoint,
            Results = material.DeferredResume!.Results.Select(result => new RuntimeDeferredToolResult(result.CallId, result.Result)).ToArray()
        };
    }

    private static async Task SuspendGraphStepAsync(AwpAssignmentSession session, AwpRootFlowExecutionMaterial material,
        AwpFlowStepLocation step, string name, JsonElement arguments, CancellationToken token)
    {
        var state = new GraphContinuation(name, material.RunId, material.FlowDefinitionHash, null, null, arguments);
        await session.Client.StoreCheckpointAsync(new(session.Context, Guid.NewGuid().ToString("N"),
            RuntimeDeferredToolProtocol.GraphCheckpointSchema, material.Digest, JsonSerializer.SerializeToElement(state, JsonOptions))
        { GraphToolStep = step.StepExecutionId }, token);
    }
}
