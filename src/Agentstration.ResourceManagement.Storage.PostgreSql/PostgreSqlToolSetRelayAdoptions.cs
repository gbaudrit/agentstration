using System.Data;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

internal sealed class ToolSetRelayAdoptionReceiptRow
{
    public required string OwnerScopeRef { get; set; }
    public Guid ActionId { get; set; }
    public required string Payload { get; set; }
}

public sealed partial class PostgreSqlResourceStore
{
    public async Task<ToolSetRelayAdoptionReceipt?> FindToolSetRelayAdoptionAsync(ResourceScopeRef scope, Guid actionId,
        CancellationToken ct)
    {
        if (scope == default || actionId == Guid.Empty) return null;
        EnsureCanWrite(scope);
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await ReadToolSetRelayAdoptionAsync(context, scope, actionId, ct);
    }

    public async Task<ToolSetRelayAdoptionCommit?> CommitToolSetRelayAdoptionAsync(Guid actionId, string evidenceKey,
        ToolSetRelayAdoptionEvidence evidence, ToolSetVersionResource publication, CancellationToken ct)
    {
        var owner = evidence.Draft.Scope;
        if (owner == default || actionId == Guid.Empty || string.IsNullOrWhiteSpace(evidenceKey)
            || !ValidToolSetRelayAdoption(evidence, publication)) return null;
        EnsureCanWrite(owner);
        var readSet = new[] { evidence.Draft, evidence.Source, evidence.FromRelay, evidence.ToRelay }.Concat(evidence.Dependencies).ToArray();
        if (readSet.Any(stamp => stamp.Scope != owner || stamp.Uid == Guid.Empty || stamp.Generation < 0
            || string.IsNullOrWhiteSpace(stamp.Kind) || string.IsNullOrWhiteSpace(stamp.Name) || string.IsNullOrWhiteSpace(stamp.ETag)))
            return null;

        await using var strategyContext = await contextFactory.CreateDbContextAsync(ct);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(token =>
                CommitToolSetRelayAdoptionCoreAsync(actionId, evidenceKey, evidence, publication, readSet, token), ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A concurrent action can win the publication or commit the same action receipt.
            var existing = await FindToolSetRelayAdoptionAsync(owner, actionId, ct);
            return existing is not null && existing.EvidenceKey == evidenceKey ? new(existing, FirstCommit: false) : null;
        }
    }

    private async Task<ToolSetRelayAdoptionCommit?> CommitToolSetRelayAdoptionCoreAsync(Guid actionId, string evidenceKey,
        ToolSetRelayAdoptionEvidence evidence, ToolSetVersionResource publication,
        ToolSetRelayAdoptionStamp[] readSet, CancellationToken ct)
    {
        var owner = evidence.Draft.Scope;
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (await ReadToolSetRelayAdoptionAsync(context, owner, actionId, ct) is { } existing)
            return existing.EvidenceKey == evidenceKey ? new(existing, FirstCommit: false) : null;

        var scope = await RequireScopeAsync(context, owner, ct);
        var uids = readSet.Select(stamp => stamp.Uid).Distinct().ToArray();
        // Lock the exact, same-owner rows in a stable order before inserting the version and receipt.
        var documents = await context.Documents.FromSqlInterpolated($"""
            SELECT * FROM management."ControlPlaneResources" WHERE "ScopeId" = {scope.Id} AND "Uid" = ANY({uids})
            ORDER BY "Uid" FOR UPDATE
            """).AsNoTracking().ToDictionaryAsync(document => document.Uid, ct);
        if (await ReadToolSetRelayAdoptionAsync(context, owner, actionId, ct) is { } concurrent)
            return concurrent.EvidenceKey == evidenceKey ? new(concurrent, FirstCommit: false) : null;
        if (readSet.Any(stamp => !documents.TryGetValue(stamp.Uid, out var document) || !MatchesToolSetRelayStamp(document, stamp)))
            return null;

        var draft = DeserializeValue<ToolSetResource>(documents[evidence.Draft.Uid]);
        var source = DeserializeValue<ToolSetVersionResource>(documents[evidence.Source.Uid]);
        if (draft.Governance.IsManaged || !draft.Definition.Enabled || source.Governance.IsManaged
            || source.ToolSetUid != evidence.Draft.Uid || source.ToolSetName != evidence.Draft.Name
            || source.ToolSetGeneration != evidence.Draft.Generation || source.Version != draft.Definition.Version
            || source.Version == publication.Version) return null;

        var etag = NewETag();
        var version = ApplySystemState(publication, Guid.NewGuid(), owner, etag);
        context.Documents.Add(new()
        {
            StorageKey = version.Uid.ToString("N"),
            Uid = version.Uid,
            Kind = version.Kind,
            Name = version.Name,
            Namespace = version.Namespace.Value,
            ScopeId = scope.Id,
            Scope = scope,
            Payload = JsonSerializer.Serialize(version, JsonOptions),
            ETag = etag,
            UpdatedAt = timeProvider.GetUtcNow()
        });
        var receipt = new ToolSetRelayAdoptionReceipt(evidenceKey,
            new(owner, version.Namespace, version.Kind, version.Name, version.Uid, version.Generation, etag));
        context.ToolSetRelayAdoptionReceipts.Add(new()
        {
            OwnerScopeRef = owner.Value,
            ActionId = actionId,
            Payload = JsonSerializer.Serialize(receipt, JsonOptions)
        });
        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(receipt, FirstCommit: true);
    }

    private static bool ValidToolSetRelayAdoption(ToolSetRelayAdoptionEvidence evidence, ToolSetVersionResource publication) =>
        evidence.Dependencies is { Count: <= 256 }
        && evidence.Draft.Kind == ToolResourceKinds.ToolSet && evidence.Source.Kind == ToolResourceKinds.ToolSetVersion
        && evidence.Draft.Namespace == evidence.Source.Namespace
        && evidence.FromRelay.Kind == ToolResourceKinds.Tool && evidence.ToRelay.Kind == ToolResourceKinds.Tool
        && evidence.FromRelay.Namespace == evidence.Draft.Namespace && evidence.ToRelay.Namespace == evidence.Draft.Namespace
        && evidence.FromRelay.Uid != evidence.ToRelay.Uid
        && publication.ScopeRef == evidence.Draft.Scope && publication.Namespace == evidence.Draft.Namespace
        && publication.ToolSetUid == evidence.Draft.Uid && publication.ToolSetName == evidence.Draft.Name
        && publication.ToolSetGeneration == evidence.Draft.Generation && publication.Kind == ToolResourceKinds.ToolSetVersion
        && publication.Generation == 1 && publication.Uid == Guid.Empty && publication.ETag is null
        && publication.Governance == ResourceGovernance.User
        && publication.Name is { Length: <= 256 } && !string.IsNullOrWhiteSpace(publication.Name)
        && publication.Name != evidence.Source.Name
        && publication.Version is { Length: <= 64 } && !string.IsNullOrWhiteSpace(publication.Version)
        && publication.Version == evidence.TargetVersion;

    private static bool MatchesToolSetRelayStamp(ControlPlaneDocument document, ToolSetRelayAdoptionStamp stamp)
    {
        if (document.Namespace != stamp.Namespace.Value || document.Kind != stamp.Kind
            || document.Name != stamp.Name || document.ETag != stamp.ETag) return false;
        using var payload = JsonDocument.Parse(document.Payload);
        var generation = payload.RootElement.TryGetProperty("generation", out var value) && value.TryGetInt64(out var number) ? number : 0;
        return generation == stamp.Generation;
    }

    private static async Task<ToolSetRelayAdoptionReceipt?> ReadToolSetRelayAdoptionAsync(ResourceManagementDbContext context,
        ResourceScopeRef owner, Guid actionId, CancellationToken ct)
    {
        var row = await context.ToolSetRelayAdoptionReceipts.AsNoTracking().SingleOrDefaultAsync(
            value => value.OwnerScopeRef == owner.Value && value.ActionId == actionId, ct);
        return row is null ? null : JsonSerializer.Deserialize<ToolSetRelayAdoptionReceipt>(row.Payload, JsonOptions)
            ?? throw new InvalidOperationException("The stored ToolSet relay adoption receipt is invalid.");
    }
}
