using System.Text.Json;

namespace Agentstration.Runtime.MicrosoftAgentFramework;

public sealed record SequentialWorkflowRevision(string ParticipantId, string RevisionId);

public sealed record SequentialDeferredWorkflowState(
    IReadOnlyList<SequentialWorkflowRevision> Participants,
    int Position,
    JsonElement Input,
    JsonElement? AgentSession = null)
{
    public bool CanResumeOn(IReadOnlyList<SequentialWorkflowRevision> participants) =>
        Participants is not null && Participants.SequenceEqual(participants)
        && Position >= 0 && Position < participants.Count
        && Input.ValueKind != JsonValueKind.Undefined && AgentSession is { ValueKind: JsonValueKind.Object };
}
