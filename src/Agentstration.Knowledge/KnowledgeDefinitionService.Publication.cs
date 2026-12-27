using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeDefinitionService
{
    private static bool LogicalName(string? value) => value is { Length: > 0 and <= 128 }
        && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static void ValidateManifest(KnowledgeDefinition definition)
    {
        var operations = definition.Manifest!.Operations;
        if (operations is not { Count: > 0 and <= 64 } || operations.Any(item => item is null)
            || operations.Select(item => (item.Unit, item.Query)).Distinct().Count() != operations.Count)
            throw InvalidRelease("Choose distinct Knowledge unit and Query pairs.");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operation in operations)
        {
            if (!definition.Units.Any(unit => unit.Key == operation.Unit && unit.Requirements.Operations.Any(item => item.Operation == "query"))
                || !LogicalName(operation.Query) || !LogicalName(operation.QueryVersion)
                || operation.Members is not { Count: > 0 and <= 64 } || operation.Members.Any(value => !LogicalName(value))
                || operation.Members.Distinct().Count() != operation.Members.Count
                || !operation.Current && !operation.Exact || operation.Discovery && !operation.Exact
                || operation.Tools is not { Count: <= 64 }
                || operation.Fields is not { Count: > 0 and <= 256 }
                || operation.Fields.Any(field => field is null || string.IsNullOrWhiteSpace(field.Name) || field.Name.Length > 256)
                || operation.Fields.Select(field => field.Name).Distinct().Count() != operation.Fields.Count
                || !operation.Fields.Any(field => field.Return))
                throw InvalidRelease("Choose a supported Query, named members and explicit field rights for each unit.");
            foreach (var tool in operation.Tools)
                if (tool is null || !LogicalName(tool.Name) || !names.Add(tool.Name) || !LogicalName(tool.Version)
                    || tool.Current && !operation.Current || (tool.Exact || tool.Fixed) && !operation.Exact
                    || tool.Discovery && (!operation.Discovery || tool.Current || tool.Exact) || tool.Fixed && (tool.Current || tool.Exact || tool.Discovery)
                    || !tool.Fixed && !tool.Current && !tool.Exact && !tool.Discovery)
                    throw InvalidRelease("Choose distinct logical Tools within the published Query policy.");
        }
    }

    /// <summary>The pinned model belongs to the reviewed Query. A new Snapshot never changes this digest.</summary>
    public static string ModelDigest(DataSourceQueryVersionResource query) =>
        query.Definition.Selection.Contract.Profile.ModelDigest;

    public static string ToolDigest(DataSourceQueryVersionResource query, KnowledgeReleaseTool tool) =>
        Fingerprint(new
        {
            query.QueryName,
            query.Version,
            query.DefinitionDigest,
            query.ContractDigest,
            tool.Name,
            ToolVersion = tool.Version,
            tool.Current,
            tool.Exact,
            tool.Fixed,
            tool.Discovery
        });

    private static void Match(string? declared, string actual)
    {
        if (string.IsNullOrWhiteSpace(actual) || !string.IsNullOrEmpty(declared) && declared != actual)
            throw InvalidRelease("A component digest does not match the reviewed publication.");
    }

    /// <summary>Validate the same immutable components at plan time, before a Pack or Bootstrap can modify the draft.</summary>
    public async Task<bool> ValidatePublicationAsync(ScopedResourceAddress address, string version, KnowledgeDefinition desired, CancellationToken ct)
    {
        ValidateDefinition(desired);
        var owner = (await resources.GetExactAsync<KnowledgeResource>(address, ct))?.Value;
        if (owner is null)
        {
            if (desired.Manifest is not null) throw InvalidRelease("Bind the local Knowledge and publish its Queries first.");
            return false;
        }
        var previous = (await resources.GetExactAsync<KnowledgeVersionResource>(new(address.ScopeRef, address.Namespace,
            KnowledgeKinds.Version, VersionName(owner.Uid, version)), ct))?.Value;
        if (previous is not null)
        {
            if (previous.Knowledge != address || previous.KnowledgeUid != owner.Uid
                || previous.Version != version || !MatchesDefinition(previous, desired))
                throw new ResourceConcurrencyException("This Knowledge version already has another publication.");
            return true;
        }
        if (desired.Manifest is { } manifest)
        {
            var pending = owner with { Definition = desired, UnitIdentities = IdentityMap(desired, owner.UnitIdentities) };
            _ = await CompileReleaseAsync(pending, BuildPublication(pending, address, version), manifest, ct);
        }
        return false;
    }

    /// <summary>Compare logical declarations, accounting for optional digests filled in only at publication.</summary>
    public static bool MatchesDefinition(KnowledgeVersionResource published, KnowledgeDefinition desired)
    {
        if (published.DisplayName != desired.DisplayName || published.Description != desired.Description
            || !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(published.Units.Select(item => item.Definition)),
                JsonSerializer.SerializeToElement(desired.Units))) return false;
        if (desired.Manifest is null) return published.Manifest is null;
        if (published.Manifest is not { } retained || retained.Operations.Count != desired.Manifest.Operations.Count
            || Digest(published) != published.Digest) return false;
        var normalized = desired.Manifest.Operations.Select((item, index) =>
        {
            var source = retained.Operations[index];
            return item with
            {
                DefinitionDigest = string.IsNullOrEmpty(item.DefinitionDigest) ? source.DefinitionDigest : item.DefinitionDigest,
                ContractDigest = string.IsNullOrEmpty(item.ContractDigest) ? source.ContractDigest : item.ContractDigest,
                ModelDigest = string.IsNullOrEmpty(item.ModelDigest) ? source.ModelDigest : item.ModelDigest,
                Tools = item.Tools.Select((tool, i) => string.IsNullOrEmpty(tool.ContractDigest) && i < source.Tools.Count
                    ? tool with { ContractDigest = source.Tools[i].ContractDigest } : tool).ToArray()
            };
        });
        return Fingerprint(normalized) == Fingerprint(retained.Operations);
    }

    private async Task<KnowledgeVersionResource> CompileReleaseAsync(KnowledgeResource owner,
        KnowledgeVersionResource publication, KnowledgeReleaseManifest manifest, CancellationToken ct)
    {
        ValidateManifest(owner.Definition);
        var major = Major(publication.Version);
        if (major < 1 || State(owner, major) != KnowledgeMajorState.Active)
            throw InvalidRelease("Only an active major may receive a new publication.");
        var operations = new List<KnowledgeReleaseOperation>();
        var evidence = new List<KnowledgeReleaseComponent>();
        foreach (var operation in manifest.Operations)
        {
            var query = await ReadComponentAsync(publication, operation, ct);
            if (query.Definition.Snapshot is not { } policy || policy.Knowledge != owner.Name || policy.KnowledgeUid != owner.Uid
                || policy.Major != major || policy.Unit != operation.Unit || policy.ProjectionUid == Guid.Empty
                || query.Definition.Selection.SourceUid == Guid.Empty || string.IsNullOrWhiteSpace(policy.Projection)
                || policy.Current != operation.Current || policy.Exact != operation.Exact || policy.Discovery != operation.Discovery
                || !policy.Members.Order().SequenceEqual(operation.Members.Order())
                || query.Definition.Fields is not { } fields || !fields.SequenceEqual(operation.Fields)
                || query.Shape is not { } shape || query.DefinitionDigest != Fingerprint(query.Definition))
                throw InvalidRelease("The exact Query publication does not match this Knowledge operation and major.");
            var model = ModelDigest(query);
            Match(operation.ModelDigest, model);
            Match(operation.DefinitionDigest, query.DefinitionDigest);
            Match(operation.ContractDigest, query.ContractDigest);
            var tools = operation.Tools.Select(tool =>
            {
                var digest = ToolDigest(query, tool);
                Match(tool.ContractDigest, digest);
                return tool with { ContractDigest = digest };
            }).ToArray();
            operations.Add(operation with
            {
                Tools = tools,
                ModelDigest = model,
                DefinitionDigest = query.DefinitionDigest,
                ContractDigest = query.ContractDigest
            });
            var selection = query.Definition.Selection;
            var profile = selection.Contract.Profile;
            var defaults = Fingerprint(new
            {
                selection.Source,
                selection.SourceUid,
                selection.AcquisitionScope,
                selection.Direct,
                policy.Projection,
                policy.ProjectionUid,
                profile.Id,
                profile.Version,
                profile.Encoding,
                query.Definition.Query,
                shape.RowSchema,
                shape.GroupSchema,
                Fields = fields.Select(field => shape.AvailableFields.SingleOrDefault(item => item.Name == field.Name)
                    ?? throw InvalidRelease("A required field has no published schema.")).ToArray()
            });
            evidence.Add(new(operation.Unit, operation.Query, query.QueryUid, query.Uid, defaults)
            { ProjectionUid = policy.ProjectionUid, SourceUid = selection.SourceUid });
        }

        var candidate = publication with { Manifest = new(operations.ToArray()), Components = evidence.ToArray() };
        var version = SemanticVersion(publication.Version);
        foreach (var other in await ListVersionsAsync(publication.Knowledge, 0, int.MaxValue, ct))
        {
            if (other.Manifest is null || other.Version == publication.Version) continue;
            var previous = SemanticVersion(other.Version);
            if (previous.Major != major) continue;
            if (Digest(other) != other.Digest) throw VersionUnavailable();
            // Publications may arrive out of semantic order. Compare in both directions against every retained neighbor.
            if (previous < version) RequireCompatible(other, candidate, previous.Minor == version.Minor);
            else RequireCompatible(candidate, other, previous.Minor == version.Minor);
        }
        return candidate;
    }

    private async Task<DataSourceQueryVersionResource> ReadComponentAsync(KnowledgeVersionResource publication,
        KnowledgeReleaseOperation operation, CancellationToken ct)
    {
        var scope = publication.ScopeRef!.Value;
        var ns = publication.Namespace;
        var owner = (await resources.GetExactAsync<DataSourceQueryResource>(
            new(scope, ns, DataSourceResourceKinds.DataSourceQuery, operation.Query), ct))?.Value;
        if (owner is null || !owner.Definition.Enabled || owner.Uid == Guid.Empty || owner.Namespace != ns || owner.ScopeRef != scope
            || !(await access.EvaluateAsync(new(owner.Uid, scope, ns, owner.Kind, owner.Generation), scope, ResourceAccessAction.Use, ct)).Allowed)
            throw VersionUnavailable();
        var version = (await resources.GetExactAsync<DataSourceQueryVersionResource>(new(scope, ns,
            DataSourceResourceKinds.DataSourceQueryVersion, DataSourceSnapshotPolicy.VersionName(operation.Query, operation.QueryVersion)), ct))?.Value;
        return version is not null && version.Uid != Guid.Empty && version.Namespace == ns && version.ScopeRef == scope
            && version.QueryUid == owner.Uid && version.QueryName == operation.Query && version.Version == operation.QueryVersion
            && version.Definition.Enabled ? version : throw VersionUnavailable();
    }

    private static void RequireCompatible(KnowledgeVersionResource earlier, KnowledgeVersionResource later, bool patch)
    {
        var before = earlier.Manifest!.Operations;
        var after = later.Manifest!.Operations;
        if (Fingerprint(earlier.Units) != Fingerprint(later.Units) || patch && before.Count != after.Count)
            throw BreakingChange();

        foreach (var old in before)
        {
            var next = after.SingleOrDefault(item => item.Unit == old.Unit && item.Query == old.Query) ?? throw BreakingChange();
            var oldEvidence = earlier.Components!.Single(item => item.Unit == old.Unit && item.Query == old.Query);
            var newEvidence = later.Components!.Single(item => item.Unit == old.Unit && item.Query == old.Query);
            if (oldEvidence.QueryUid != newEvidence.QueryUid || oldEvidence.DefaultsDigest != newEvidence.DefaultsDigest
                || old.ModelDigest != next.ModelDigest
                || old.Current != next.Current || old.Exact != next.Exact || old.Discovery != next.Discovery
                || !old.Members.Order().SequenceEqual(next.Members.Order()) || old.Fields.Count != next.Fields.Count
                || patch && old.Tools.Count != next.Tools.Count)
                throw BreakingChange();
            foreach (var field in old.Fields)
            {
                var updated = next.Fields.SingleOrDefault(item => item.Name == field.Name) ?? throw BreakingChange();
                if (updated.Return != field.Return || field.Filter && !updated.Filter || field.Sort && !updated.Sort
                    || patch && field != updated) throw BreakingChange();
            }
            foreach (var tool in old.Tools)
            {
                var updated = next.Tools.SingleOrDefault(item => item.Name == tool.Name) ?? throw BreakingChange();
                if (updated.Current != tool.Current || updated.Exact != tool.Exact || updated.Fixed != tool.Fixed
                    || updated.Discovery != tool.Discovery) throw BreakingChange();
            }
        }
        foreach (var added in after.Where(item => !before.Any(old => old.Unit == item.Unit && old.Query == item.Query)))
        {
            var addedEvidence = later.Components!.Single(item => item.Unit == added.Unit && item.Query == added.Query);
            if (!before.Any(old => old.Unit == added.Unit && old.ModelDigest == added.ModelDigest
                && !added.Members.Except(old.Members).Any() && earlier.Components!.Any(item =>
                    item.Unit == old.Unit && item.Query == old.Query && item.ProjectionUid == addedEvidence.ProjectionUid
                    && item.SourceUid == addedEvidence.SourceUid)))
                throw BreakingChange();
        }
    }

    private static KnowledgeProjectionException BreakingChange() =>
        new("knowledge_release_incompatible", "The change requires a new major, or a minor for compatible optional additions.");
}
