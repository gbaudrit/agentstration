using System.Text.Json;
using Agentstration.Awp.Abstractions;
using Agentstration.Flows;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.MicrosoftAgentFramework;

namespace Agentstration.Runtime.Worker.MicrosoftAgentFramework;

internal sealed partial class AwpAssignmentExecutor
{
    private async Task<AwpAssignmentExecutionResult> ExecuteDeferredSequentialAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, FlowVersion version, CancellationToken cancellationToken)
    {
        var remaining = material.DeferredWorkflowDeadline - session.AuthorityTime;
        if (remaining is null || remaining <= TimeSpan.Zero) throw new AwpExecutionTimedOutException();
        using var timeout = new CancellationTokenSource(remaining.Value, session.TimeProvider);
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        try
        {
            return await ExecuteSequentialParticipantsAsync(session, material, version, execution.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new AwpExecutionTimedOutException();
        }
    }

    private async Task<AwpAssignmentExecutionResult> ExecuteSequentialParticipantsAsync(AwpAssignmentSession session,
        AwpRootFlowExecutionMaterial material, FlowVersion version, CancellationToken cancellationToken)
    {
        if (version is not { Graph: null, Definition: OrchestrationFlowDefinition { Pattern: SequentialOrchestrationPattern { IncludeFullHistory: false } } workflow }
            || material.Resume is not null)
            throw new AwpExecutionNotSupportedException("deferred_workflow_shape_unsupported", "This workflow cannot suspend for deferred Tools.");
        var participants = workflow.Participants.Select(participant => material.Agents.Single(agent => agent.ParticipantId == participant.Id)).ToArray();
        var pins = participants.Select(agent => new SequentialWorkflowRevision(agent.ParticipantId, agent.RevisionId)).ToArray();
        var first = 0;
        var input = material.Input;
        SequentialDeferredWorkflowState? saved = null;
        if (material.DeferredResume is { } resume)
        {
            var checkpoint = await session.Client.GetCheckpointAsync(new(session.Context, resume.CheckpointId), cancellationToken);
            if (checkpoint.SchemaVersion != RuntimeDeferredToolProtocol.WorkflowCheckpointSchema || checkpoint.CompatibilityKey != material.Digest)
                throw IncompatibleCheckpoint();
            saved = checkpoint.Payload.Deserialize<SequentialDeferredWorkflowState>(JsonOptions);
            if (saved is null || !saved.CanResumeOn(pins))
                throw IncompatibleCheckpoint();
            first = saved.Position;
            input = saved.Input;
        }
        else
        {
            await CompleteStepAsync(session, material, "Input", input, null, cancellationToken);
        }

        for (var index = first; index < participants.Length; index++)
        {
            var agent = participants[index];
            var step = await OpenStepAsync(session, material, agent.ParticipantId, cancellationToken);
            if (index != first || saved is null)
                await session.AppendEventAsync(AwpExecutionEventKind.StepStarted, new(material.RunId, FlowStep: step), null, null, cancellationToken);
            var toolIds = agent.DeferredToolIds;
            AgentDeferredToolSession? deferred = toolIds.Count == 0 ? null : new(toolIds);
            if (index == first && saved is not null)
            {
                if (deferred is null) throw IncompatibleCheckpoint();
                deferred = deferred with
                {
                    Session = saved.AgentSession,
                    Results = material.DeferredResume!.Results.Select(result => new RuntimeDeferredToolResult(result.CallId, result.Result)).ToArray()
                };
            }
            var result = await ExecuteFlowAgentAsync(session, material, agent, step, input, cancellationToken,
                deferred: deferred, workflowCheckpoint: new(pins, index, input));
            if (result.Suspension is not null) return new AwpAssignmentExecutionResult(null) { SuspendedForTool = true };
            input = AgentResultValue(agent, result.Output, AgentDeclaredOutput(agent, material.RunId, Contracts(material)), material.RunId, agent.ParticipantId);
            await session.AppendEventAsync(AwpExecutionEventKind.StepCompleted, new(material.RunId, FlowStep: step), JsonSerializer.SerializeToElement(new
            {
                status = "succeeded",
                output = input,
                turns = 1,
                agentResourceId = agent.AgentName,
                agentVersion = agent.Generation,
                modelProfileResourceId = agent.ModelProfileName,
                usage = result.Usage is null ? null : new
                {
                    inputTokens = result.Usage.InputTokens,
                    outputTokens = result.Usage.OutputTokens,
                    totalTokens = result.Usage.TotalTokens
                }
            }), null, cancellationToken);
        }
        await CompleteStepAsync(session, material, "Output", input, null, cancellationToken);
        return new(input);
    }

    private static AwpExecutionNotSupportedException IncompatibleCheckpoint() =>
        new("deferred_workflow_checkpoint_incompatible", "The deferred Tool checkpoint does not match the published workflow participants.");
}
