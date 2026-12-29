using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.Knowledge;

/// <summary>Publication state lives outside ordinary Snapshot reads and is retired with the pinned publication.</summary>
public sealed partial class KnowledgeProtectedFragments(IRuntimeExecutionStateStore states, IDataProtectionProvider protection,
    ISecretResolver secrets, TimeProvider clock, IServiceScopeFactory services) : IRuntimeDocumentDisclosure
{
    private const string StateType = "knowledge-protected-fragments";
    private const int MaximumOccurrences = 128;

    private sealed class DictionaryContent
    {
        public Guid SourceUid { get; init; }
        public Dictionary<string, string> Fragments { get; init; } = [];
        public Guid[] Recipients { get; init; } = [];
        public Guid[] ToolUids { get; init; } = [];
    }

    private sealed record Occurrence(long Start, string Name);
    private sealed record Mapping(Guid SourceUid, string Digest, Occurrence[] Occurrences, Dictionary<string, string> Values)
    {
        public override string ToString() => "[protected]";
    }

    private static string Partition(Guid projection) => $"snapshot-map-{projection:N}";

    [GeneratedRegex(@"^[A-Z][A-Z0-9_]{0,62}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Key();

    private async Task<DictionaryContent> DictionaryAsync(ProjectionResource source, ResourceReference reference, CancellationToken ct)
    {
        try
        {
            using var secret = await secrets.ResolveAsync(new(reference.Resolve(source.Namespace, SecretResourceKinds.Secret), reference.ScopeRef),
                new(source.ScopeRef!.Value, source.Address), ct);
            if (secret is null || secret.Value.AccessValue().Length > 65536) throw Invalid();
            var content = JsonSerializer.Deserialize<DictionaryContent>(secret.Value.AccessValue().Span, JsonSerializerOptions.Web);
            if (content is null || content.SourceUid == Guid.Empty || content.SourceUid != source.Uid ||
                content.Fragments is not { Count: >= 1 and <= 64 } ||
                content.Fragments.Any(p => !Key().IsMatch(p.Key) || string.IsNullOrEmpty(p.Value) || p.Value.Length > 512) ||
                content.Fragments.Values.Distinct(StringComparer.Ordinal).Count() != content.Fragments.Count ||
                content.Recipients is null || content.ToolUids is null)
                throw Invalid();
            return content;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Do not surface serializer paths, dictionary values or provider errors.
            throw Invalid();
        }
    }

    public async Task<(JsonElement Records, KnowledgeFragmentReceipt Receipt)> ProtectAsync(
        ProjectionResource source, Guid workspace, Guid projection, string artifactId, JsonElement records,
        CancellationToken ct)
    {
        if (source.Definition.ProtectedFragments is not { } config || records.ValueKind != JsonValueKind.Array ||
            records.GetRawText().Length > 1024 * 1024 || workspace == Guid.Empty || projection == Guid.Empty)
            throw Invalid();
        var dictionary = await DictionaryAsync(source, config.Dictionary, ct);
        var sorted = dictionary.Fragments.OrderByDescending(pair => pair.Value.Length)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        var inserted = new List<string>();
        var output = new List<Dictionary<string, JsonElement>>();
        foreach (var record in records.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (record.ValueKind != JsonValueKind.Object) throw Invalid();
            var row = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in record.EnumerateObject())
            {
                if (property.Name.Contains("[[", StringComparison.Ordinal) || row.ContainsKey(property.Name)) throw Invalid();
                var value = property.Value;
                if (config.Fields.Contains(property.Name, StringComparer.Ordinal))
                {
                    if (value.ValueKind != JsonValueKind.String) throw Invalid();
                    value = JsonSerializer.SerializeToElement(Rewrite(value.GetString()!));
                }
                else CheckUnprotected(value);
                row.Add(property.Name, value);
            }
            if (config.Fields.Any(field => !row.ContainsKey(field))) throw Invalid();
            output.Add(row);
        }
        var projected = JsonSerializer.SerializeToElement(output);
        var encoded = StorageRecordSets.Encode(projected.EnumerateArray().ToArray());
        var text = Encoding.UTF8.GetString(encoded);
        var occurrences = new List<Occurrence>();
        long scalar = 0;
        var index = 0;
        while (index < text.Length)
        {
            if (text.AsSpan(index).StartsWith("[[d:/", StringComparison.Ordinal) && (index == 0 || text[index - 1] != '\\'))
            {
                if (occurrences.Count == inserted.Count ||
                    !text.AsSpan(index).StartsWith($"[[d:/{inserted[occurrences.Count]}]]", StringComparison.Ordinal)) throw Invalid();
                occurrences.Add(new(scalar, inserted[occurrences.Count]));
            }
            index += Rune.GetRuneAt(text, index).Utf16SequenceLength;
            scalar++;
        }
        if (occurrences.Count != inserted.Count) throw Invalid();
        var map = new Mapping(source.Uid, StorageRecordSets.Digest(encoded), occurrences.ToArray(),
            inserted.Distinct(StringComparer.Ordinal).ToDictionary(key => key, key => dictionary.Fragments[key], StringComparer.Ordinal));
        var scope = ResourceScopeRef.Workspace(workspace);
        var id = StorageRecordSets.Digest(Encoding.UTF8.GetBytes(artifactId));
        var payload = JsonSerializer.SerializeToUtf8Bytes(map);
        try
        {
            var protector = Protector(scope, projection, id);
            var proposed = new RuntimeExecutionState(scope, Partition(projection), StateType, id,
                JsonSerializer.SerializeToElement(protector.Protect(payload)), clock.GetUtcNow());
            var retained = await states.TryCreateAsync(proposed, ct) ? proposed
                : await states.GetExactAsync(scope, Partition(projection), StateType, id, ct) ?? throw Invalid();
            var cipher = retained.Payload.GetBytesFromBase64();
            if (!protector.Unprotect(cipher).AsSpan().SequenceEqual(payload)) throw Invalid();
            return (projected, new(id, StorageRecordSets.Digest(cipher), config.RuleId, config.Dictionary));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw Invalid(); }
        finally { CryptographicOperations.ZeroMemory(payload); }

        void CheckUnprotected(JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.String:
                    var textValue = value.GetString()!;
                    if (textValue.Contains("[[", StringComparison.Ordinal) ||
                        sorted.Any(pair => textValue.Contains(pair.Value, StringComparison.Ordinal))) throw Invalid();
                    break;
                case JsonValueKind.Object:
                    foreach (var child in value.EnumerateObject())
                    {
                        if (child.Name.Contains("[[", StringComparison.Ordinal)) throw Invalid();
                        CheckUnprotected(child.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in value.EnumerateArray()) CheckUnprotected(item);
                    break;
            }
        }

        string Rewrite(string input)
        {
            var result = new StringBuilder(input.Length);
            var position = 0;
            while (position < input.Length)
            {
                ct.ThrowIfCancellationRequested();
                var nearest = input.Length;
                KeyValuePair<string, string> selected = default;
                foreach (var pair in sorted)
                {
                    var found = input.IndexOf(pair.Value, position, StringComparison.Ordinal);
                    if (found < 0 || found >= nearest) continue;
                    nearest = found;
                    selected = pair;
                }
                result.Append(RuntimeReferenceStream.EscapeLiteral(input[position..nearest]));
                if (nearest == input.Length) break;
                if (inserted.Count >= MaximumOccurrences) throw Invalid();
                result.Append(System.Globalization.CultureInfo.InvariantCulture, $"[[d:/{selected.Key}]]");
                inserted.Add(selected.Key);
                position = nearest + selected.Value.Length;
            }
            return result.ToString();
        }
    }

    private IDataProtector Protector(ResourceScopeRef scope, Guid projection, string id) =>
        protection.CreateProtector("Agentstration.Knowledge.ProtectedFragments.v1", scope.Value, projection.ToString("N"), id);

    private async Task<Mapping> LoadAsync(KnowledgeSnapshotResource snapshot, KnowledgeSnapshotArtifact artifact, CancellationToken ct)
    {
        var scope = snapshot.ScopeRef!.Value;
        var receipt = artifact.ProtectedFragments ?? throw Invalid();
        var saved = await states.GetExactAsync(scope, Partition(snapshot.ProjectionUid), StateType, receipt.Id, ct) ?? throw Invalid();
        var cipher = saved.Payload.GetBytesFromBase64();
        if (StorageRecordSets.Digest(cipher) != receipt.Digest) throw Invalid();
        var payload = Protector(scope, snapshot.ProjectionUid, receipt.Id).Unprotect(cipher);
        try
        {
            var map = JsonSerializer.Deserialize<Mapping>(payload);
            if (map is null || map.Digest != artifact.Sha256 || map.SourceUid != snapshot.KnowledgeSourceUid) throw Invalid();
            return map;
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
    }

    public Task RetireAsync(KnowledgeSnapshotResource snapshot, CancellationToken ct) =>
        states.DeleteExactAsync(snapshot.ScopeRef!.Value, Partition(snapshot.ProjectionUid), StateType, ct);

    private static KnowledgeProjectionException Invalid() =>
        new("knowledge_protection_unavailable", "The protected publication is unavailable.");
}
