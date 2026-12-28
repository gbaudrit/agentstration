using Agentstration.Reconciliation.Contracts;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Agentstration.ResourcePlanning.Storage.PostgreSql;

internal sealed class ReconciliationExecutionDocument
{
    public Guid ActorId { get; set; }
    public required string Scope { get; set; }
    public Guid OperationId { get; set; }
    public long Version { get; set; }
    public required string PlanJson { get; set; }
    public required string StateJson { get; set; }

    public ReconciliationExecutionEntry ToEntry() => new(new(ActorId, Scope, OperationId), Version, PlanJson, StateJson);
}

public sealed class PostgreSqlReconciliationExecutionStore(IDbContextFactory<ResourcePlanningDbContext> contextFactory)
    : IReconciliationExecutionStore
{
    public async Task<ReconciliationExecutionEntry?> GetAsync(ReconciliationExecutionKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await Match(context, key).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return row?.ToEntry();
    }

    public async Task<ReconciliationExecutionEntry> GetOrCreateAsync(ReconciliationExecutionKey key, string planJson, string stateJson,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        ReconciliationExecutionStorageLimits.ValidatePlan(planJson);
        ReconciliationExecutionStorageLimits.ValidateState(stateJson);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await Match(context, key).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (existing is not null) return existing.ToEntry();

        var row = new ReconciliationExecutionDocument
        {
            ActorId = key.ActorId,
            Scope = key.Scope,
            OperationId = key.OperationId,
            Version = 1,
            PlanJson = planJson,
            StateJson = stateJson
        };
        context.ReconciliationExecutions.Add(row);
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return row.ToEntry();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            var winner = await GetAsync(key, cancellationToken);
            if (winner is null) throw;
            return winner;
        }
    }

    public async Task<ReconciliationExecutionEntry?> TryUpdateAsync(ReconciliationExecutionKey key, long expectedVersion,
        string stateJson, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        key.Validate();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedVersion);
        ReconciliationExecutionStorageLimits.ValidateState(stateJson);
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var row = await Match(context, key).SingleOrDefaultAsync(cancellationToken);
        if (row is null || row.Version != expectedVersion) return null;

        row.Version = checked(expectedVersion + 1);
        row.StateJson = stateJson;
        try
        {
            await context.SaveChangesAsync(cancellationToken);
            return row.ToEntry();
        }
        catch (DbUpdateConcurrencyException)
        {
            return null;
        }
    }

    private static IQueryable<ReconciliationExecutionDocument> Match(ResourcePlanningDbContext context, ReconciliationExecutionKey key) =>
        context.ReconciliationExecutions.Where(value => value.ActorId == key.ActorId && value.Scope == key.Scope && value.OperationId == key.OperationId);
}
