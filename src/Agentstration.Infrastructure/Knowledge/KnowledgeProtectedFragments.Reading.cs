using System.Text;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.Knowledge;

public sealed partial class KnowledgeProtectedFragments
{
    public async Task<RuntimeDocumentRead[]> DescribeAsync(ProjectionResource source, KnowledgeAccessResult native,
        RequestContext context, CancellationToken ct)
    {
        if (native.ProtectedSnapshot is not { } snapshot || native.SourceUid != source.Uid ||
            snapshot.KnowledgeSourceUid != source.Uid || snapshot.Name != native.SnapshotId ||
            snapshot.ScopeRef != ResourceScopeRef.Workspace(context.WorkspaceId)) return [];
        try
        {
            var results = new List<RuntimeDocumentRead>();
            var excerpts = native.Chunks.Select((chunk, index) =>
                    (chunk.DocumentId, Range: chunk.Range, Text: chunk.Content, Pointer: $"/chunks/{index}/content"))
                .Concat(native.Matches.Select((match, index) =>
                    (match.DocumentId, Range: match.ReadRange, Text: match.Excerpt, Pointer: $"/matches/{index}/excerpt")));
            foreach (var group in excerpts.GroupBy(excerpt => excerpt.DocumentId, StringComparer.Ordinal))
            {
                var artifact = snapshot.Artifacts.Single(a => a.ArtifactId == group.Key);
                if (artifact.ProtectedFragments is not { } receipt) continue;
                var map = await LoadAsync(snapshot, artifact, ct);
                var entitled = await CanReadAsync(source, receipt, context.PrincipalId, null, ct);
                foreach (var excerpt in group)
                {
                    var occurrences = new List<RuntimeDocumentOccurrence>();
                    var range = excerpt.Range;
                    var runes = excerpt.Text.EnumerateRunes().ToArray();
                    if (range.End - range.Start != runes.Length) throw Invalid();
                    foreach (var visible in map.Occurrences)
                    {
                        var marker = $"[[d:/{visible.Name}]]";
                        if (visible.Start < range.Start || visible.Start + marker.Length > range.End) continue;
                        var offset = 0;
                        for (var index = 0; index < visible.Start - range.Start; index++)
                            offset += runes[index].Utf16SequenceLength;
                        if (!excerpt.Text.AsSpan(offset).StartsWith(marker, StringComparison.Ordinal)) throw Invalid();
                        occurrences.Add(new(offset, visible.Name));
                    }
                    if (occurrences.Count == 0) continue;
                    results.Add(new(context.TenantId, context.WorkspaceId, context.PrincipalId, source.ScopeRef!.Value.Value,
                        source.Namespace.Value, source.Name, source.Uid, snapshot.Name, snapshot.Uid, artifact.ArtifactId,
                        artifact.Sha256, receipt.Id, receipt.RuleId, excerpt.Pointer, range.Start, range.End,
                        occurrences.ToArray(), entitled));
                }
            }
            return results.ToArray();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new KnowledgeAccessException("knowledge_protection_unavailable", "Protected content is unavailable.");
        }
    }

    private async Task<bool> CanReadAsync(ProjectionResource source, KnowledgeFragmentReceipt receipt,
        Guid recipient, Guid? tool, CancellationToken ct)
    {
        if (!source.Definition.Enabled || source.Definition.ProtectedFragments?.Dictionary != receipt.Dictionary ||
            recipient == Guid.Empty) return false;
        try
        {
            var current = await DictionaryAsync(source, receipt.Dictionary, ct);
            return current.Recipients.Contains(recipient) && (tool is null || current.ToolUids.Contains(tool.Value));
        }
        catch (KnowledgeProjectionException) { return false; }
    }

    public async Task<string?> ResolveAsync(RuntimeDocumentRead read, string fragment, Guid recipient,
        Guid? destinationTool, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!read.CanDisclose || read.Principal != recipient || !read.Occurrences.Any(o => o.Name == fragment)) return null;
        try
        {
            using var scope = services.CreateScope();
            var authority = scope.ServiceProvider.GetRequiredService<IKnowledgeFragmentAuthority>();
            if (await authority.AuthorizeAsync(read, recipient, ct) is not { } allowed) return null;
            var (source, snapshot) = allowed;
            if (source.Uid != read.SourceUid) return null;
            if (snapshot.Uid != read.SnapshotUid || snapshot.Name != read.Snapshot ||
                snapshot.ScopeRef != ResourceScopeRef.Workspace(read.Workspace) ||
                snapshot.KnowledgeSourceUid != read.SourceUid) return null;
            var artifact = snapshot.Artifacts.SingleOrDefault(a => a.ArtifactId == read.ArtifactId);
            if (artifact?.ProtectedFragments is not { } receipt || receipt.Id != read.MappingId ||
                receipt.RuleId != read.RuleId || artifact.Sha256 != read.Sha256) return null;
            var map = await LoadAsync(snapshot, artifact, ct);
            var marker = $"[[d:/{fragment}]]";
            if (!map.Occurrences.Any(o => o.Name == fragment && o.Start >= read.Start && o.Start + marker.Length <= read.End)
                || !await CanReadAsync(source, receipt, recipient, destinationTool, ct)) return null;
            ct.ThrowIfCancellationRequested();
            return map.Values.GetValueOrDefault(fragment);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Missing, retired, inaccessible and corrupt publications all have the same masked presentation.
            return null;
        }
    }
}

public sealed record AuthorizedFragmentDocument(ProjectionResource Source, KnowledgeSnapshotResource Snapshot);
public interface IKnowledgeFragmentAuthority
{
    Task<AuthorizedFragmentDocument?> AuthorizeAsync(RuntimeDocumentRead read, Guid recipient, CancellationToken ct);
}

internal sealed class KnowledgeFragmentAuthority(ICurrentRequestContext caller, ProjectionCompositionService sources,
    KnowledgeSnapshotService snapshots, IKnowledgeSnapshotContentReader content) : IKnowledgeFragmentAuthority
{
    public async Task<AuthorizedFragmentDocument?> AuthorizeAsync(RuntimeDocumentRead read, Guid recipient, CancellationToken ct)
    {
        if (!caller.IsInitialized || caller.Current.PrincipalId != recipient ||
            caller.Current.WorkspaceId != read.Workspace || caller.Current.TenantId != read.Tenant ||
            caller.AccessMode != ControlPlaneAccessMode.Workspace) return null;
        var id = new ProjectionId(read.Source, ResourceNamespace.Parse(read.Namespace), ResourceScopeRef.Parse(read.SourceScope));
        var source = (await sources.ResolveForUseAsync(id, ResourceScopeRef.Workspace(read.Workspace), ct)).Value;
        if (source.Uid != read.SourceUid) return null;
        var snapshot = await snapshots.ResolveForRetrievalAsync(id, read.Snapshot, ct);
        if (snapshot.Uid != read.SnapshotUid) return null;
        await snapshots.EnsureNewReadAllowedAsync(source, snapshot, ct);
        var artifact = snapshot.Artifacts.SingleOrDefault(a => a.ArtifactId == read.ArtifactId);
        if (artifact?.ProtectedFragments?.Id != read.MappingId || artifact.Sha256 != read.Sha256) return null;
        _ = await content.ReadAsync(snapshot, artifact, ct);
        return new(source, snapshot);
    }
}
