using System.Data;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.Flows.Storage.Sqlite;

public sealed partial class SqliteFlowRepository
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
            return await CommitAgentAdoptionCoreAsync(actionId, evidence, adoptedAgent, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is SqliteException { SqliteErrorCode: 19 })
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
        var documents = await context.Documents.Where(row => row.Key == definitionKey || row.Key == sourceKey)
            .ToListAsync(cancellationToken);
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
            UPDATE "FlowResources"
            SET "Payload" = json_set("Payload", '$.publication', json_object(
                'version', json_extract("Payload", '$.publication.value.version'),
                'eTag', json_extract("Payload", '$.publication.eTag'),
                'publishedAt', json_extract("Payload", '$.publication.value.publishedAt'),
                'definitionHash', json_extract("Payload", '$.publication.value.definitionHash')))
            WHERE "Kind" = 'agentAdoptionReceipt' AND json_type("Payload", '$.publication.value') = 'object'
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
