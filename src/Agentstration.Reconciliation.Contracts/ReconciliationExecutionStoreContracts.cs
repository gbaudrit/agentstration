using System.Text;

namespace Agentstration.Reconciliation.Contracts;

public sealed record ReconciliationExecutionKey(Guid ActorId, string Scope, Guid OperationId)
{
    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfEqual(ActorId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(OperationId, Guid.Empty);
        ArgumentException.ThrowIfNullOrWhiteSpace(Scope);
        if (Scope.Length > 128 || Scope.Any(char.IsControl))
            throw new ArgumentOutOfRangeException(nameof(Scope));
    }
}

public sealed record ReconciliationExecutionEntry(ReconciliationExecutionKey Key, long Version, string PlanJson, string StateJson);

public interface IReconciliationExecutionStore
{
    Task<ReconciliationExecutionEntry?> GetAsync(ReconciliationExecutionKey key, CancellationToken cancellationToken);

    /// <summary>Creates version 1 or returns the original entry for the same key. The stored plan is immutable.</summary>
    Task<ReconciliationExecutionEntry> GetOrCreateAsync(ReconciliationExecutionKey key, string planJson, string stateJson,
        CancellationToken cancellationToken);

    /// <summary>Returns the entry written at the next version, or null if the expected version is no longer current.</summary>
    Task<ReconciliationExecutionEntry?> TryUpdateAsync(ReconciliationExecutionKey key, long expectedVersion, string stateJson,
        CancellationToken cancellationToken);
}

public static class ReconciliationExecutionStorageLimits
{
    public static void ValidatePlan(string planJson) => Validate(planJson, 256 * 1024, nameof(planJson));

    public static void ValidateState(string stateJson) => Validate(stateJson, 64 * 1024, nameof(stateJson));

    private static void Validate(string value, int maximumBytes, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        if (Encoding.UTF8.GetByteCount(value) > maximumBytes)
            throw new ArgumentOutOfRangeException(parameterName, "The execution evidence exceeds the storage limit.");
    }
}
