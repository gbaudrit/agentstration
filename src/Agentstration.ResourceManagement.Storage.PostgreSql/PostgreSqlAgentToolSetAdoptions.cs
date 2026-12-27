using System.Data;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

internal sealed class AgentToolSetAdoptionReceiptRow
{
    public required string OwnerScopeRef { get; set; }
    public Guid ActionId { get; set; }
    public required string Payload { get; set; }
}

public sealed partial class PostgreSqlResourceStore
{
    public async Task<AgentToolSetAdoptionReceipt?> FindToolSetAdoptionAsync(ResourceScopeRef owner, Guid actionId,
        CancellationToken ct)
    {
        if (owner == default || actionId == Guid.Empty) return null;
        EnsureCanWrite(owner);
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await ReadAgentToolSetAdoptionAsync(context, owner, actionId, ct);
    }

    public async Task<AgentToolSetAdoptionCommit?> CommitToolSetAdoptionAsync(Guid actionId, string evidenceKey,
        AgentToolSetAdoptionEvidence evidence, AgentRevision revision, CancellationToken ct)
    {
        var owner = evidence.Agent.Scope;
        if (owner == default || actionId == Guid.Empty || string.IsNullOrWhiteSpace(evidenceKey)
            || !CanPersistAgentToolSetAdoption(evidence, revision)) return null;
        EnsureCanWrite(owner);
        var readSet = new[] { evidence.Agent, evidence.SourceRevision, evidence.ToolSet, evidence.PreviousToolSet, evidence.TargetToolSet }
            .Concat(evidence.Dependencies.Select(dependency => dependency.Resource)).ToArray();
        if (readSet.Any(stamp => stamp.Scope == default || stamp.Uid == Guid.Empty || stamp.Generation < 0
            || string.IsNullOrWhiteSpace(stamp.Kind) || string.IsNullOrWhiteSpace(stamp.Name) || string.IsNullOrWhiteSpace(stamp.ETag)))
            return null;

        await using var strategyContext = await contextFactory.CreateDbContextAsync(ct);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(token => CommitAgentToolSetAdoptionAsync(actionId, evidenceKey, evidence, revision, readSet, token), ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            var existing = await FindToolSetAdoptionAsync(owner, actionId, ct);
            return existing is not null && existing.EvidenceKey == evidenceKey ? new(existing, FirstCommit: false) : null;
        }
    }

    private async Task<AgentToolSetAdoptionCommit?> CommitAgentToolSetAdoptionAsync(Guid actionId, string evidenceKey,
        AgentToolSetAdoptionEvidence evidence, AgentRevision revision, AgentAdoptionResourceVersion[] readSet, CancellationToken ct)
    {
        var owner = evidence.Agent.Scope;
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (await ReadAgentToolSetAdoptionAsync(context, owner, actionId, ct) is { } existing)
            return existing.EvidenceKey == evidenceKey ? new(existing, FirstCommit: false) : null;

        var uids = readSet.Select(stamp => stamp.Uid).Distinct().ToArray();
        var documents = await context.Documents.FromSqlInterpolated($"""
            SELECT * FROM management."ControlPlaneResources" WHERE "Uid" = ANY({uids})
            ORDER BY "Uid" FOR UPDATE
            """).AsNoTracking().Include(document => document.Scope).ToDictionaryAsync(document => document.Uid, ct);
        if (await ReadAgentToolSetAdoptionAsync(context, owner, actionId, ct) is { } concurrent)
            return concurrent.EvidenceKey == evidenceKey ? new(concurrent, FirstCommit: false) : null;
        if (readSet.Any(stamp => !documents.TryGetValue(stamp.Uid, out var document) || !MatchesAdoptionVersion(document, stamp)))
            return null;

        var agentRow = documents[evidence.Agent.Uid];
        var draft = DeserializeValue<AgentResource>(agentRow);
        var source = DeserializeValue<AgentRevision>(documents[evidence.SourceRevision.Uid]);
        var toolSet = DeserializeValue<ToolSetResource>(documents[evidence.ToolSet.Uid]);
        var previous = DeserializeValue<ToolSetVersionResource>(documents[evidence.PreviousToolSet.Uid]);
        var target = DeserializeValue<ToolSetVersionResource>(documents[evidence.TargetToolSet.Uid]);
        if (draft.Governance.IsManaged || source.Governance.IsManaged || toolSet.Governance.IsManaged
            || !toolSet.Definition.Enabled || source.AgentUid != agentRow.Uid || source.AgentName != draft.Name
            || source.AgentNamespace != draft.Namespace || source.AgentVersion != draft.Generation - 1
            || source.DefinitionHash != evidence.SourceDefinitionHash
            || previous.ToolSetUid != toolSet.Uid || target.ToolSetUid != toolSet.Uid
            || previous.ToolSetName != toolSet.Name || target.ToolSetName != toolSet.Name
            || previous.Version != evidence.PreviousVersion || target.Version != evidence.TargetVersion
            || previous.DefinitionHash != evidence.PreviousHash || target.DefinitionHash != evidence.TargetHash
            || previous.Governance.IsManaged || target.Governance.IsManaged
            || draft.Definition.ToolSets is not [var selection] || selection.ToolSet.Name != toolSet.Name
            || (selection.ToolSet.Namespace ?? draft.Namespace) != toolSet.Namespace || (selection.ToolSet.ScopeRef ?? owner) != owner
            || selection.Version != target.Version
            || !MatchesStoredToolSetAssignment(source.Definition, previous) || !MatchesStoredToolSetAssignment(revision.Definition, target))
            return null;

        foreach (var dependency in evidence.Dependencies.OrderBy(value => value.Resource.Uid))
            if (!await CanUseAdoptionResourceAsync(context, agentRow.Scope, documents[dependency.Resource.Uid], dependency.AccessPolicyETag, ct))
                return null;

        var suffixedName = AgentRevision.NameFor(draft.Name, draft.Generation, agentRow.Uid);
        if (await context.Documents.AsNoTracking().AnyAsync(document => document.ScopeId == agentRow.ScopeId
            && document.Namespace == agentRow.Namespace && document.Kind == AgentResourceKinds.AgentRevision
            && (document.Name == revision.Name || document.Name == suffixedName), ct))
            return null;

        var etag = NewETag();
        var published = ApplySystemState(revision, Guid.NewGuid(), owner, etag);
        context.Documents.Add(new()
        {
            StorageKey = published.Uid.ToString("N"),
            Uid = published.Uid,
            Kind = published.Kind,
            Name = published.Name,
            Namespace = published.Namespace.Value,
            ScopeId = agentRow.ScopeId,
            Payload = JsonSerializer.Serialize(published, JsonOptions),
            ETag = etag,
            UpdatedAt = timeProvider.GetUtcNow()
        });
        var receipt = new AgentToolSetAdoptionReceipt(evidenceKey, AdoptionVersion(published, owner), published.DefinitionHash);
        context.AgentToolSetAdoptionReceipts.Add(new()
        {
            OwnerScopeRef = owner.Value,
            ActionId = actionId,
            Payload = JsonSerializer.Serialize(receipt, JsonOptions)
        });
        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(receipt, FirstCommit: true);
    }

    private static bool MatchesStoredToolSetAssignment(ResolvedAgentDefinition definition, ToolSetVersionResource publication) =>
        definition.ToolSetAssignments.Count == 1 && definition.ToolSetAssignments.Single() is { } assignment
        && assignment.ToolSetUid == publication.Uid && assignment.ToolSetScopeRef == publication.ScopeRef
        && assignment.ToolSetNamespace == publication.Namespace && assignment.ToolSetName == publication.ToolSetName
        && assignment.ToolSetGeneration == publication.Generation && assignment.Version == publication.Version
        && assignment.DefinitionHash == publication.DefinitionHash;

    private static bool CanPersistAgentToolSetAdoption(AgentToolSetAdoptionEvidence evidence, AgentRevision revision) =>
        evidence.Dependencies is { Count: <= 256 }
        && evidence.Agent.Kind == AgentResourceKinds.Agent && evidence.Agent.Generation > 1
        && evidence.SourceRevision.Kind == AgentResourceKinds.AgentRevision
        && evidence.ToolSet.Kind == ToolResourceKinds.ToolSet
        && evidence.PreviousToolSet.Kind == ToolResourceKinds.ToolSetVersion && evidence.TargetToolSet.Kind == ToolResourceKinds.ToolSetVersion
        && evidence.SourceRevision.Scope == evidence.Agent.Scope && evidence.ToolSet.Scope == evidence.Agent.Scope
        && evidence.PreviousToolSet.Scope == evidence.Agent.Scope && evidence.TargetToolSet.Scope == evidence.Agent.Scope
        && evidence.SourceRevision.Namespace == evidence.Agent.Namespace && evidence.ToolSet.Namespace == evidence.Agent.Namespace
        && evidence.PreviousToolSet.Namespace == evidence.Agent.Namespace && evidence.TargetToolSet.Namespace == evidence.Agent.Namespace
        && evidence.PreviousToolSet.Uid != evidence.TargetToolSet.Uid && evidence.PreviousVersion != evidence.TargetVersion
        && revision.Kind == AgentResourceKinds.AgentRevision && revision.ScopeRef == evidence.Agent.Scope
        && revision.Namespace == evidence.Agent.Namespace && revision.AgentNamespace == evidence.Agent.Namespace
        && revision.AgentUid == evidence.Agent.Uid && revision.AgentName == evidence.Agent.Name && revision.AgentVersion == evidence.Agent.Generation
        && revision.Definition.AgentId == evidence.Agent.Uid && revision.Definition.AgentVersion == evidence.Agent.Generation
        && revision.Definition.DefinitionHash == revision.DefinitionHash && !string.IsNullOrWhiteSpace(revision.DefinitionHash)
        && revision.Uid == Guid.Empty && revision.ETag is null && revision.Governance == ResourceGovernance.User
        && revision.ToolSetAdoptionSource == evidence.SourceRevision.Uid && revision.ModelProfileAdoptionSource is null
        && revision.Name == AgentRevision.NameFor(evidence.Agent.Name, evidence.Agent.Generation);

    private static async Task<AgentToolSetAdoptionReceipt?> ReadAgentToolSetAdoptionAsync(ResourceManagementDbContext context,
        ResourceScopeRef owner, Guid actionId, CancellationToken ct)
    {
        var row = await context.AgentToolSetAdoptionReceipts.AsNoTracking().SingleOrDefaultAsync(
            value => value.OwnerScopeRef == owner.Value && value.ActionId == actionId, ct);
        return row is null ? null : JsonSerializer.Deserialize<AgentToolSetAdoptionReceipt>(row.Payload, JsonOptions)
            ?? throw new InvalidOperationException("The stored Agent ToolSet adoption receipt is invalid.");
    }

    private static bool IsSuffixedAgentRevision(Resource resource) => resource is AgentRevision revision
        && revision.Name == AgentRevision.NameFor(revision.AgentName, revision.AgentVersion, revision.AgentUid);

    private static async Task EnsureAgentToolSetAdoptionSlotAsync(ResourceManagementDbContext context,
        ResourceScopeRow scope, AgentRevision revision, CancellationToken ct)
    {
        // The ToolSet adoption commit locks this same Agent before taking the canonical slot.
        _ = await context.Documents.FromSqlInterpolated($"""
            SELECT * FROM management."ControlPlaneResources" WHERE "Uid" = {revision.AgentUid}
                AND "ScopeId" = {scope.Id} AND "Kind" = {AgentResourceKinds.Agent} FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(ct);
        var canonicalName = AgentRevision.NameFor(revision.AgentName, revision.AgentVersion);
        var canonical = await context.Documents.AsNoTracking().SingleOrDefaultAsync(document => document.ScopeId == scope.Id
            && document.Namespace == revision.Namespace.Value && document.Kind == AgentResourceKinds.AgentRevision
            && document.Name == canonicalName, ct);
        if (canonical is not null && DeserializeValue<AgentRevision>(canonical) is { ToolSetAdoptionSource: not null } adopted
            && adopted.AgentUid == revision.AgentUid && adopted.AgentVersion == revision.AgentVersion)
            throw new ResourceConcurrencyException("This Agent generation already has a ToolSet adoption revision.");
    }
}
