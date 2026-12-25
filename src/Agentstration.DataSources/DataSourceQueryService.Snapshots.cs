using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Security.Contracts;

namespace Agentstration.DataSources;

public sealed partial class DataSourceQueryService
{
    private sealed record SnapshotReceipt(string Anchor, DataSourceSnapshotEvidence Evidence, string Authority, string Target);

    private static bool HasSnapshotArguments(DataSourceQueryExecutionRequest request) =>
        request.SnapshotId is not null || request.Contribution is not null || request.ArtifactId is not null
        || request.KnowledgeVersion is not null;

    private static void ValidateSnapshotPolicy(DataSourceQueryProperties definition)
    {
        if (definition.Snapshot is not { } policy) return;
        if (definition.Selection.Direct || definition.Selection.StorePublication is not null
            || definition.Fields is not { Count: > 0 } || policy.Major < 1 || policy.KnowledgeUid == Guid.Empty
            || policy.ProjectionUid == Guid.Empty || !Identifier(policy.Knowledge) || !Identifier(policy.Unit)
            || !Identifier(policy.Projection) || !MembersValid(policy.Members)
            || !policy.Current && !policy.Exact || policy.Discovery && !policy.Exact)
            throw Error("data_source_query_snapshot_policy");
    }

    private static bool Identifier(string? id) => id is { Length: > 0 and <= 200 }
        && !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl);

    private static bool MembersValid(IReadOnlyList<string>? members) => members is { Count: > 0 and <= 64 }
        && members.All(Identifier) && members.Distinct(StringComparer.Ordinal).Count() == members.Count;

    internal static void ValidateSnapshotTool(DataSourceSnapshotPolicy policy, DataSourceSnapshotTool tool)
    {
        if (!Identifier(tool.Name) || !Identifier(tool.Version) || !Identifier(tool.Release) || !MembersValid(tool.Members)
            || tool.Members.Except(policy.Members, StringComparer.Ordinal).Any()
            || tool.Current && !policy.Current || tool.Exact && !policy.Exact
            || tool.Discovery && (!policy.Discovery || tool.Current || tool.Exact || tool.FixedSnapshotId is not null)
            || !tool.Discovery && !tool.Current && !tool.Exact && tool.FixedSnapshotId is null
            || tool.FixedSnapshotId is not null && (!policy.Exact || tool.Current || tool.Exact
                || !Identifier(tool.FixedSnapshotId) || tool.Members.Count != 1)
            || tool.FixedArtifactId is not null && (tool.FixedSnapshotId is null || !Identifier(tool.FixedArtifactId)))
            throw Error("data_source_query_snapshot_tool");
    }

    private IDataSourceSnapshotGateway SnapshotGateway => snapshots ?? throw Error("data_source_query_snapshot_unavailable");

    internal async Task<SnapshotAdmission> VerifyOfferAsync(DataSourceQueryVersionResource version,
        DataSourceSnapshotTool tool, CancellationToken ct)
    {
        ValidateSnapshotTool(version.Definition.Snapshot ?? throw Error("data_source_query_snapshot_tool"), tool);
        return await SnapshotGateway.AuthorizeAsync(version, tool.Release, tool, null, execution.ConsumerScope, ct);
    }

    internal Task<SnapshotAdmission> AdmitSnapshotAsync(DataSourceQueryVersionResource version,
        DataSourceSnapshotTool offer, string? admitted, CancellationToken ct) =>
        SnapshotGateway.AuthorizeAsync(version, admitted, offer, null, execution.ConsumerScope, ct);

    public async Task<JsonElement> ListSnapshotsAsync(DataSourceQueryReference reference, DataSourceSnapshotSearch search,
        CancellationToken ct, DataSourceSnapshotTool? tool = null, SnapshotCaller? caller = null, string? contract = null)
    {
        await authorization.EnsurePermissionAsync(execution.RequireContext("data_source_context_required"), AuthorizationPermissions.RunsExecute, ct);
        var version = await ResolveAsync(reference, ct);
        if (version.Definition.Snapshot is not { Discovery: true } owner || (tool is null) != (caller is null)
            || tool is not null && (!tool.Discovery || contract != version.ContractDigest || reference.Version is null))
            throw Error("data_source_query_discovery_denied");
        if (tool is not null) ValidateSnapshotTool(owner, tool);
        await documents.EnsureSourceUseAsync(version.Definition.Selection, ct);
        var admission = await SnapshotGateway.AuthorizeAsync(version, caller?.AdmittedRelease, tool, caller, execution.ConsumerScope, ct);
        if (!admission.Discovery) throw Error("data_source_query_discovery_denied");
        var selected = admission.QueryVersion == version.Version ? version
            : await ResolveAsync(reference with { Version = admission.QueryVersion }, ct);
        if (selected.Definition.Snapshot is not { Discovery: true }
            || selected.DefinitionDigest != admission.DefinitionDigest || selected.ContractDigest != admission.ContractDigest
            || selected.Definition.Selection.SourceUid != version.Definition.Selection.SourceUid)
            throw Error("data_source_query_contract_mismatch");
        var page = await SnapshotGateway.ListAsync(selected, admission, search, execution.ConsumerScope, ct);
        await ReauthorizeAsync(reference, version, admission, tool, caller, ct);
        await AuditAsync(SecurityAuditActions.DataSourceQueryExecuted, execution.ConsumerScope, ct);
        return page;
    }

    private async Task<DataSourceQueryExecutionResult> ExecuteSnapshotAsync(DataSourceQueryReference reference,
        DataSourceQueryExecutionRequest request, string? expectedContract, DataSourceQueryVersionResource version,
        DataSourceSnapshotTool? tool, SnapshotCaller? caller, SnapshotReceipt? receipt, string referenceHash,
        string? innerCursor, JsonElement? effective, CancellationToken ct)
    {
        var anchor = receipt is null ? version : await ResolveAsync(reference with { Version = receipt.Anchor }, ct);
        var policy = anchor.Definition.Snapshot ?? throw Error("data_source_query_snapshot_policy");
        if (expectedContract is not null && expectedContract != anchor.ContractDigest)
            throw Error("data_source_query_contract_mismatch");
        if (tool is not null)
        {
            ValidateSnapshotTool(policy, tool);
            if (tool.Discovery || request.KnowledgeVersion is not null || reference.Version is null
                || expectedContract is null || tool.FixedSnapshotId is not null && HasSnapshotArguments(request))
                throw Error("data_source_query_snapshot_tool");
        }
        await documents.EnsureSourceUseAsync(anchor.Definition.Selection, ct);
        var release = receipt?.Evidence.Release ?? caller?.AdmittedRelease ?? request.KnowledgeVersion;
        var admission = await SnapshotGateway.AuthorizeAsync(anchor, release, tool, caller, execution.ConsumerScope, ct);
        if (receipt is not null && (admission.Authority != receipt.Authority || admission.QueryVersion != version.Version))
            throw Error("data_source_query_cursor_invalid");
        if (admission.QueryVersion != version.Version)
            version = await ResolveAsync(reference with { Version = admission.QueryVersion }, ct);
        if (version.Definition.Snapshot is null || version.DefinitionDigest != admission.DefinitionDigest
            || version.ContractDigest != admission.ContractDigest || version.Shape is null
            || version.Definition.Selection.SourceUid != anchor.Definition.Selection.SourceUid)
            throw Error("data_source_query_contract_mismatch");

        var snapshot = receipt?.Evidence.SnapshotId ?? tool?.FixedSnapshotId ?? request.SnapshotId;
        var member = receipt?.Evidence.Contribution ?? (tool?.FixedSnapshotId is null ? request.Contribution : tool.Members.Single());
        var artifact = receipt?.Evidence.ArtifactId ?? tool?.FixedArtifactId ?? request.ArtifactId;
        if (snapshot is not null && !Identifier(snapshot) || artifact is not null && !Identifier(artifact)
            || member is not null && !admission.Members.Contains(member, StringComparer.Ordinal)
            || receipt is null && (snapshot is null ? !admission.Current : !admission.Exact))
            throw Error("data_source_query_snapshot_selection");
        var definition = version.Definition with { Fields = admission.Fields };
        effective ??= profile.Apply(definition, version.Shape, request);
        var target = await SnapshotGateway.ResolveAsync(version, admission, caller, snapshot, member, artifact, execution.ConsumerScope, ct);
        var pinned = new SnapshotReceipt(anchor.Version, target.Evidence, admission.Authority, Digest(target));
        if (receipt is not null && pinned != receipt) throw Error("data_source_query_cursor_invalid");

        var result = await documents.QuerySnapshotAsync(version.Definition.Selection, target, new()
        {
            Profile = version.Definition.Selection.Contract.Profile,
            Query = innerCursor is null ? effective : null,
            PageSize = innerCursor is null ? request.PageSize : null,
            Cursor = innerCursor
        }, ct);
        await ReauthorizeAsync(reference, anchor, admission, tool, caller, ct);
        var verified = await SnapshotGateway.ResolveAsync(version, admission, caller, target.Evidence.SnapshotId,
            target.Evidence.Contribution, target.Evidence.ArtifactId, execution.ConsumerScope, ct);
        if (Digest(verified) != pinned.Target) throw Error("data_source_query_snapshot_unavailable");
        var exact = reference with { Version = version.Version };
        var next = result.NextCursor is null ? null : protector.Protect(JsonSerializer.Serialize(new Continuation(
            "query/v1", referenceHash, exact, version.Uid, version.DefinitionDigest, result.NextCursor, effective, pinned), Json));
        if (next?.Length > limits.NamedQueryMaximumCursorCharacters) throw Error("data_source_query_cursor_limit");
        await AuditAsync(SecurityAuditActions.DataSourceQueryExecuted, execution.ConsumerScope, ct);
        return new(exact, version.Uid, version.DefinitionDigest, version.ContractDigest,
            result with { NextCursor = null, StoreUid = null, ArtifactId = target.Evidence.ArtifactId }, next)
        { EffectiveQuery = effective, Snapshot = target.Evidence };
    }

    private async Task ReauthorizeAsync(DataSourceQueryReference reference, DataSourceQueryVersionResource anchor,
        SnapshotAdmission selection, DataSourceSnapshotTool? tool, SnapshotCaller? caller, CancellationToken ct)
    {
        await authorization.EnsurePermissionAsync(execution.RequireContext("data_source_context_required"), AuthorizationPermissions.RunsExecute, ct);
        var currentVersion = await ResolveAsync(reference with { Version = anchor.Version }, ct);
        await documents.EnsureSourceUseAsync(currentVersion.Definition.Selection, ct);
        var live = await SnapshotGateway.AuthorizeAsync(currentVersion, selection.Release, tool, caller, execution.ConsumerScope, ct);
        if (live.Authority != selection.Authority) throw Error("data_source_query_access_denied");
    }
}
