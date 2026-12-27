using System.Text.Json.Serialization;

namespace Agentstration.Reconciliation.Contracts;

public sealed record ReconciliationExecutionRequest(Guid OperationId, ReconciliationPreviewRequest Review, string ExpectedDigest);

public sealed record ReconciliationExecutionAction(string Consumer, string Action, string Status, string? Reason = null,
    string? Publication = null);

public sealed record ReconciliationExecutionResult(Guid OperationId, string Status, IReadOnlyList<ReconciliationExecutionAction> Actions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyDictionary<string, string>? ConsumerNames { get; init; }
}

public interface IReconciliationExecutionService
{
    Task<ReconciliationExecutionResult> ExecuteAsync(ReconciliationExecutionRequest request, CancellationToken cancellationToken);
    Task<ReconciliationExecutionResult?> GetAsync(Guid operationId, CancellationToken cancellationToken);
    Task<ReconciliationExecutionResult?> ResumeAsync(Guid operationId, CancellationToken cancellationToken);
    Task<ReconciliationExecutionResult?> CancelAsync(Guid operationId, CancellationToken cancellationToken);
}
