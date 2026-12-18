namespace Agentstration.Resources;

public enum ExecutionCausalEvidenceKind { ToolFlow, AttributedPreparation, ReusedPreparation, SharedPreparation, UnknownPreparation }

/// <summary>Server-recorded evidence in the owning execution's journal.</summary>
public sealed record ExecutionCausalEvidence(ExecutionCausalEvidenceKind Kind, string OperationId, string? FlowRunId = null,
    ToolInvocationOwner? InvocationOwner = null);

public interface IExecutionCausalEvidenceRecord
{
    ExecutionCausalEvidence? CausalEvidence { get; set; }
}
