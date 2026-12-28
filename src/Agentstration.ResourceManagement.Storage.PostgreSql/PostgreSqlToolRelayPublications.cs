using System.Data;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

internal sealed class ToolRelayPublicationReceiptRow
{
    public required string OwnerScopeRef { get; set; }
    public Guid ActionId { get; set; }
    public required string Payload { get; set; }
}

public sealed partial class PostgreSqlResourceStore
{
    public async Task<ToolRelayPublicationReceipt?> FindRelayPublicationAsync(ResourceScopeRef scope, Guid actionId,
        CancellationToken ct)
    {
        if (scope == default || actionId == Guid.Empty) return null;
        EnsureCanWrite(scope);
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        return await ReadRelayPublicationAsync(context, scope, actionId, ct);
    }

    public async Task<ToolRelayPublicationReceipt?> CommitRelayPublicationAsync(Guid actionId, string evidenceKey,
        ToolRelayPublicationEvidence evidence, ToolDefinitionVersionResource publication, ToolResource materialized,
        CancellationToken ct)
    {
        var owner = evidence.Draft.Scope;
        if (owner == default || actionId == Guid.Empty || string.IsNullOrWhiteSpace(evidenceKey)
            || !ValidRelayPublication(evidence, publication, materialized)) return null;
        EnsureCanWrite(owner);
        ToolRelayPublicationStamp[] readSet =
        [
            evidence.Draft, evidence.PreviousPublication, evidence.PreviousMaterialization,
            evidence.Upstream, evidence.UpstreamProvider, evidence.RelayProvider
        ];
        if (readSet.Any(stamp => stamp.Scope != owner || stamp.Namespace != evidence.Draft.Namespace
            || stamp.Uid == Guid.Empty || stamp.Generation < 0 || string.IsNullOrWhiteSpace(stamp.Name)
            || string.IsNullOrWhiteSpace(stamp.ETag))) return null;

        await using var strategyContext = await contextFactory.CreateDbContextAsync(ct);
        var strategy = strategyContext.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(token =>
                CommitRelayPublicationCoreAsync(actionId, evidenceKey, evidence, publication, materialized, readSet, token), ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A concurrent action can take either slot, or commit this action first.
            var existing = await FindRelayPublicationAsync(owner, actionId, ct);
            return existing?.EvidenceKey == evidenceKey ? existing : null;
        }
    }

    private async Task<ToolRelayPublicationReceipt?> CommitRelayPublicationCoreAsync(Guid actionId, string evidenceKey,
        ToolRelayPublicationEvidence evidence, ToolDefinitionVersionResource publication, ToolResource materialized,
        ToolRelayPublicationStamp[] readSet, CancellationToken ct)
    {
        var owner = evidence.Draft.Scope;
        await using var context = await contextFactory.CreateDbContextAsync(ct);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        if (await ReadRelayPublicationAsync(context, owner, actionId, ct) is { } existing)
            return existing.EvidenceKey == evidenceKey ? existing : null;

        var scope = await RequireScopeAsync(context, owner, ct);
        var uids = readSet.Select(stamp => stamp.Uid).Distinct().ToArray();
        // Lock the reviewed same-owner rows in a stable order until both publications and the receipt commit.
        var documents = await context.Documents.FromSqlInterpolated($"""
            SELECT * FROM management."ControlPlaneResources" WHERE "ScopeId" = {scope.Id} AND "Uid" = ANY({uids})
            ORDER BY "Uid" FOR UPDATE
            """).AsNoTracking().ToDictionaryAsync(document => document.Uid, ct);
        if (await ReadRelayPublicationAsync(context, owner, actionId, ct) is { } concurrent)
            return concurrent.EvidenceKey == evidenceKey ? concurrent : null;
        if (readSet.Any(stamp => !documents.TryGetValue(stamp.Uid, out var document) || !MatchesRelayPublicationStamp(document, stamp)))
            return null;
        if (!ValidRelayReadSet(evidence, documents)) return null;

        var version = ApplySystemState(publication, publication.Uid, owner, NewETag());
        var tool = ApplySystemState(materialized, Guid.NewGuid(), owner, NewETag());
        var now = timeProvider.GetUtcNow();
        context.Documents.AddRange(NewRelayPublicationDocument(version, scope, now), NewRelayPublicationDocument(tool, scope, now));
        var receipt = new ToolRelayPublicationReceipt(evidenceKey, RelayPublicationStamp(version, owner), RelayPublicationStamp(tool, owner));
        context.ToolRelayPublicationReceipts.Add(new()
        {
            OwnerScopeRef = owner.Value,
            ActionId = actionId,
            Payload = JsonSerializer.Serialize(receipt, JsonOptions)
        });
        await context.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return receipt;
    }

    private static bool ValidRelayPublication(ToolRelayPublicationEvidence evidence,
        ToolDefinitionVersionResource publication, ToolResource materialized)
    {
        var draft = evidence.Draft;
        return draft.Kind == ToolResourceKinds.ToolDefinition && evidence.PreviousPublication.Kind == ToolResourceKinds.ToolDefinitionVersion
            && evidence.PreviousMaterialization.Kind == ToolResourceKinds.Tool && evidence.Upstream.Kind == ToolResourceKinds.Tool
            && evidence.UpstreamProvider.Kind == ToolResourceKinds.ToolProvider && evidence.RelayProvider.Kind == ToolResourceKinds.ToolProvider
            && evidence.RelayProvider.Name == AgentstrationToolProvider.Name && evidence.UpstreamProvider.Uid != evidence.RelayProvider.Uid
            && evidence.PreviousMaterialization.Uid != evidence.Upstream.Uid
            && evidence.PreviousSourceGeneration >= 0 && evidence.Upstream.Generation > evidence.PreviousSourceGeneration
            && !string.IsNullOrWhiteSpace(evidence.PreviousVersion) && !string.IsNullOrWhiteSpace(evidence.TargetVersion)
            && evidence.TargetVersion != evidence.PreviousVersion
            && evidence.PreviousPublication.Name == ToolDefinitionService.VersionName(draft.Name, evidence.PreviousVersion)
            && evidence.PreviousMaterialization.Name == AgentstrationToolProvider.ToolResourceName(evidence.PreviousPublication.Name)
            && FreshRelayResource(publication, draft, ToolResourceKinds.ToolDefinitionVersion) && publication.Uid != Guid.Empty
            && publication.Name == ToolDefinitionService.VersionName(draft.Name, evidence.TargetVersion)
            && publication.DefinitionUid == draft.Uid && publication.DefinitionName == draft.Name
            && publication.RelayDepth == 1 && publication.BindingIdentities.Count == 0
            && publication.Definition is RelayToolDefinitionProperties { Enabled: true, Publish: false } relay
            && relay.Version == evidence.TargetVersion && MatchesRelayTarget(relay.Target, evidence.Upstream, evidence.Upstream.Generation)
            && publication.Source is { } source && MatchesRelaySnapshot(source.Tool, evidence.Upstream, evidence.Upstream.Generation)
            && MatchesRelaySnapshot(source.Provider, evidence.UpstreamProvider, evidence.UpstreamProvider.Generation)
            && FreshRelayResource(materialized, draft, ToolResourceKinds.Tool) && materialized.Uid == Guid.Empty
            && materialized.Name == AgentstrationToolProvider.ToolResourceName(publication.Name)
            && MatchesRelayMaterialization(materialized, publication, evidence.RelayProvider);
    }

    private static bool ValidRelayReadSet(ToolRelayPublicationEvidence evidence, Dictionary<Guid, ControlPlaneDocument> documents)
    {
        var draft = DeserializeValue<ToolDefinitionResource>(documents[evidence.Draft.Uid]);
        var previous = DeserializeValue<ToolDefinitionVersionResource>(documents[evidence.PreviousPublication.Uid]);
        var previousTool = DeserializeValue<ToolResource>(documents[evidence.PreviousMaterialization.Uid]);
        var upstream = DeserializeValue<ToolResource>(documents[evidence.Upstream.Uid]);
        var upstreamProvider = DeserializeValue<ToolProviderResource>(documents[evidence.UpstreamProvider.Uid]);
        var relayProvider = DeserializeValue<ToolProviderResource>(documents[evidence.RelayProvider.Uid]);
        return !draft.Governance.IsManaged && draft.Definition is RelayToolDefinitionProperties { Enabled: true } draftRelay
            && draftRelay.Version == evidence.TargetVersion && MatchesRelayTarget(draftRelay.Target, evidence.Upstream, evidence.Upstream.Generation)
            && !previous.Governance.IsManaged && previous.DefinitionUid == evidence.Draft.Uid && previous.DefinitionName == evidence.Draft.Name
            && previous.Definition is RelayToolDefinitionProperties priorRelay && priorRelay.Version == evidence.PreviousVersion
            && MatchesRelayTarget(priorRelay.Target, evidence.Upstream, evidence.PreviousSourceGeneration)
            && previous.Source is { } source && MatchesRelaySnapshot(source.Tool, evidence.Upstream, evidence.PreviousSourceGeneration)
            && MatchesRelaySnapshot(source.Provider, evidence.UpstreamProvider, source.Provider.Generation)
            && source.Provider.Generation <= evidence.UpstreamProvider.Generation
            && !previousTool.Governance.IsManaged && MatchesRelayMaterialization(previousTool, previous, evidence.RelayProvider)
            && upstream.Definition is { Enabled: true, Discovery.Available: true, Schema: not null }
            && MatchesRelayProvider(upstream.Definition.Provider, evidence.Upstream, evidence.UpstreamProvider)
            && upstreamProvider.Definition.Enabled && upstreamProvider.Definition.Mcp?.Internal != true
            && relayProvider.Definition is { Enabled: true, ProviderType: ToolProviderType.Mcp, Mcp.Internal: true };
    }

    private static bool FreshRelayResource(Resource resource, ToolRelayPublicationStamp draft, string kind) =>
        resource.ScopeRef == draft.Scope && resource.Namespace == draft.Namespace && resource.Kind == kind
        && resource.ApiVersion == ResourceApiVersions.CoreV1 && resource.Generation == 1 && resource.ETag is null
        && resource.Governance == ResourceGovernance.User && resource.Name is { Length: > 0 and <= 256 };

    private static bool MatchesRelayTarget(ToolRelayTarget target, ToolRelayPublicationStamp stamp, long generation) =>
        target.ScopeRef == stamp.Scope && target.Namespace == stamp.Namespace && target.Name == stamp.Name
        && target.Uid == stamp.Uid && target.Generation == generation;

    private static bool MatchesRelaySnapshot(Resource resource, ToolRelayPublicationStamp stamp, long generation) =>
        resource.ScopeRef == stamp.Scope && resource.Namespace == stamp.Namespace && resource.Kind == stamp.Kind
        && resource.Name == stamp.Name && resource.Uid == stamp.Uid && resource.Generation == generation;

    private static bool MatchesRelayProvider(ResourceReference? provider, ToolRelayPublicationStamp tool, ToolRelayPublicationStamp expected) =>
        provider is not null && provider.Name == expected.Name
        && (provider.ScopeRef ?? tool.Scope) == expected.Scope && (provider.Namespace ?? tool.Namespace) == expected.Namespace;

    private static bool MatchesRelayMaterialization(ToolResource tool, ToolDefinitionVersionResource publication,
        ToolRelayPublicationStamp provider) =>
        tool.Definition is { Enabled: true, Discovery.Available: true, Schema: not null } definition
        && definition.Version == publication.Definition.Version && definition.ExternalId == publication.Name
        && definition.RequiresApproval == publication.Definition.RequiresApproval
        && definition.Provider is { } reference && reference.Name == provider.Name
        && reference.ScopeRef == provider.Scope && reference.Namespace == provider.Namespace
        && HasRelayIdentity(definition.Metadata, "agentstration.toolDefinitionUid", publication.DefinitionUid)
        && HasRelayIdentity(definition.Metadata, "agentstration.toolPublicationUid", publication.Uid);

    private static bool HasRelayIdentity(IReadOnlyDictionary<string, JsonElement> metadata, string key, Guid uid) =>
        metadata.TryGetValue(key, out var element) && element.ValueKind == JsonValueKind.String
        && element.TryGetGuid(out var found) && found == uid;

    private static bool MatchesRelayPublicationStamp(ControlPlaneDocument document, ToolRelayPublicationStamp stamp)
    {
        if (document.Namespace != stamp.Namespace.Value || document.Kind != stamp.Kind
            || document.Name != stamp.Name || document.ETag != stamp.ETag) return false;
        using var payload = JsonDocument.Parse(document.Payload);
        var generation = payload.RootElement.TryGetProperty("generation", out var value) && value.TryGetInt64(out var number) ? number : 0;
        return generation == stamp.Generation;
    }

    private static ControlPlaneDocument NewRelayPublicationDocument<T>(T resource, ResourceScopeRow scope, DateTimeOffset now)
        where T : Resource => new()
        {
            StorageKey = resource.Uid.ToString("N"),
            Uid = resource.Uid,
            Kind = resource.Kind,
            Name = resource.Name,
            Namespace = resource.Namespace.Value,
            ScopeId = scope.Id,
            Scope = scope,
            Payload = JsonSerializer.Serialize(resource, JsonOptions),
            ETag = resource.ETag!,
            UpdatedAt = now
        };

    private static ToolRelayPublicationStamp RelayPublicationStamp(Resource resource, ResourceScopeRef owner) =>
        new(owner, resource.Namespace, resource.Kind, resource.Name, resource.Uid, resource.Generation, resource.ETag!);

    private static async Task<ToolRelayPublicationReceipt?> ReadRelayPublicationAsync(ResourceManagementDbContext context,
        ResourceScopeRef owner, Guid actionId, CancellationToken ct)
    {
        var row = await context.ToolRelayPublicationReceipts.AsNoTracking().SingleOrDefaultAsync(
            value => value.OwnerScopeRef == owner.Value && value.ActionId == actionId, ct);
        return row is null ? null : JsonSerializer.Deserialize<ToolRelayPublicationReceipt>(row.Payload, JsonOptions)
            ?? throw new InvalidOperationException("The stored Tool relay publication receipt is invalid.");
    }
}
