using System.Data;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Agentstration.Flows.Storage.PostgreSql;

public sealed partial class PostgreSqlFlowRepository
{
    private const string AgentAdoptionReceiptKind = "agentAdoptionReceipt";

    public bool SupportsAgentAdoption => true;

    public async Task<bool> HasAgentAdoptionDraftAsync(ResourceScopeRef owner, FlowId flow, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await HasAgentAdoptionDraftAsync(context, owner, flow, cancellationToken);
    }

    public async Task<FlowAgentAdoptionReceipt?> FindAgentAdoptionAsync(ResourceScopeRef owner, Guid actionId,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await FindAgentAdoptionAsync(context, owner, actionId, cancellationToken);
    }

    public async Task<FlowAgentAdoptionCommit> CommitAgentAdoptionAsync(Guid actionId, FlowAgentAdoptionEvidence evidence,
        FlowTargetReference adoptedAgent, CancellationToken cancellationToken)
    {
        if (actionId == Guid.Empty) throw new ArgumentException("An adoption requires a stable action identity.", nameof(actionId));
        try
        {
            await using var strategyContext = await contextFactory.CreateDbContextAsync(cancellationToken);
            var strategy = strategyContext.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(token => CommitAgentAdoptionCoreAsync(actionId, evidence, adoptedAgent, token), cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            var concurrent = await FindAgentAdoptionAsync(evidence.Owner, actionId, cancellationToken);
            if (concurrent is not null) return ReplayAgentAdoption(concurrent, evidence, adoptedAgent);
            throw new FlowConcurrencyException("The selected Flow publication conflicts with a concurrent write.");
        }
    }

    private async Task<FlowAgentAdoptionCommit> CommitAgentAdoptionCoreAsync(Guid actionId, FlowAgentAdoptionEvidence evidence,
        FlowTargetReference adoptedAgent, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        if (await FindAgentAdoptionAsync(context, evidence.Owner, actionId, cancellationToken) is { } existing)
            return ReplayAgentAdoption(existing, evidence, adoptedAgent);

        var definitionKey = DefinitionKey(evidence.Owner, evidence.Flow);
        var sourceKey = VersionKey(evidence.Owner, evidence.Flow, evidence.SourceVersion);
        // Row locks order the reviewed Flow evidence before concurrent mutations.
        var documents = await context.Documents.FromSqlInterpolated($"""
            SELECT * FROM flow."FlowResources"
            WHERE "Key" IN ({definitionKey}, {sourceKey})
            ORDER BY "Key" FOR UPDATE
            """).ToListAsync(cancellationToken);
        if (await FindAgentAdoptionAsync(context, evidence.Owner, actionId, cancellationToken) is { } concurrent)
            return ReplayAgentAdoption(concurrent, evidence, adoptedAgent);
        var definition = documents.SingleOrDefault(row => row.Key == definitionKey && row.Kind == DefinitionKind);
        var source = documents.SingleOrDefault(row => row.Key == sourceKey && row.Kind == VersionKind);
        if (definition is null || source is null || await HasAgentAdoptionDraftAsync(context, evidence.Owner, evidence.Flow, cancellationToken))
            throw new FlowConcurrencyException("The selected Flow evidence has changed.");

        var now = timeProvider.GetUtcNow();
        var publication = evidence.BuildPublication(ToFlow(definition), ToVersion(source), adoptedAgent, now);
        var document = Document(evidence.Owner, VersionKey(evidence.Owner, evidence.Flow, evidence.TargetVersion), VersionKind,
            evidence.Flow, evidence.TargetVersion, publication, now);
        var receipt = new FlowAgentAdoptionReceipt(evidence, adoptedAgent,
            new(publication.Version, document.ETag, publication.PublishedAt, publication.DefinitionHash!));
        context.Documents.Add(document);
        context.Documents.Add(Document(evidence.Owner, AgentAdoptionReceiptKey(evidence.Owner, actionId), AgentAdoptionReceiptKind,
            evidence.Flow, null, receipt, now));
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(receipt, true);
    }

    private static Task<int> MinimizeLegacyAgentAdoptionReceiptsAsync(FlowDbContext context, CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlRawAsync(
            """
            UPDATE flow."FlowResources"
            SET "Payload" = jsonb_set("Payload"::jsonb, ARRAY['publication'], jsonb_build_object(
                'version', "Payload"::jsonb -> 'publication' -> 'value' -> 'version',
                'eTag', "Payload"::jsonb -> 'publication' -> 'eTag',
                'publishedAt', "Payload"::jsonb -> 'publication' -> 'value' -> 'publishedAt',
                'definitionHash', "Payload"::jsonb -> 'publication' -> 'value' -> 'definitionHash'))::text
            WHERE "Kind" = 'agentAdoptionReceipt' AND jsonb_typeof("Payload"::jsonb -> 'publication' -> 'value') = 'object'
            """, cancellationToken);

    private static Task<bool> HasAgentAdoptionDraftAsync(FlowDbContext context, ResourceScopeRef owner, FlowId flow,
        CancellationToken cancellationToken) =>
        context.Documents.AnyAsync(row => row.ScopeRef == owner.Value && row.Namespace == flow.Namespace.Value
            && row.FlowId == flow.Value && row.Kind == DraftKind, cancellationToken);

    private async Task<FlowAgentAdoptionReceipt?> FindAgentAdoptionAsync(FlowDbContext context, ResourceScopeRef owner,
        Guid actionId, CancellationToken cancellationToken)
    {
        var key = AgentAdoptionReceiptKey(owner, actionId);
        var document = await context.Documents.AsNoTracking().SingleOrDefaultAsync(row => row.Key == key, cancellationToken);
        return document is null ? null : Deserialize<FlowAgentAdoptionReceipt>(document);
    }

    private static FlowAgentAdoptionCommit ReplayAgentAdoption(FlowAgentAdoptionReceipt receipt, FlowAgentAdoptionEvidence evidence,
        FlowTargetReference target) =>
        receipt.Evidence == evidence && receipt.AdoptedAgent == target
            ? new(receipt, false)
            : throw new FlowConcurrencyException("This action identity has different reviewed evidence.");

    private static string AgentAdoptionReceiptKey(ResourceScopeRef owner, Guid actionId) =>
        $"{ScopePrefix(owner)}agent-adoption:{actionId:D}";
}
