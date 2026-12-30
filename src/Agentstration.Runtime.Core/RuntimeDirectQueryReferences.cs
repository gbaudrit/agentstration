using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

/// <summary>Server-only evidence for the exact page of an acquisition or Snapshot. No source values.</summary>
public sealed record RuntimeDirectQueryRead(Guid Tenant, Guid Workspace, Guid Principal, ResourceScopeRef Consumer, string QueryReference,
    Guid VersionUid, string DefinitionDigest, string ContractDigest, string Acquisition, Guid AcquisitionUid,
    string Publication, string ProtectedPage)
{
    public bool IsSnapshot { get; init; }
    public bool IsMaterialized { get; init; }
    public override string ToString() => "[query receipt]";
}

public sealed record RuntimeQuerySourceTool(ResourceScopeRef Scope, ResourceNamespace Namespace, string Name, Guid Uid, long Generation,
    Guid ProviderUid, long ProviderGeneration);
public sealed record RuntimeAuthorizedQueryPage(JsonElement Documents, JsonElement? RowSchema)
{
    public override string ToString() => "[authorized query page]";
}

public interface IRuntimeDirectQueryAuthority
{
    Task<RuntimeAuthorizedQueryPage?> ReadAsync(RuntimeDirectQueryRead evidence, RuntimeQuerySourceTool tool, CancellationToken ct);
}

public sealed partial class RuntimeReferenceRegistry
{
    private const string QueryRead = "@direct-query";
    private const string QueryDocument = "@direct-document";
    private const string DocumentPath = "/result/page/documents/";
    private sealed record SourceRead(RuntimeDirectQueryRead Read, RuntimeQuerySourceTool Tool);
    private sealed record Field(string Name, string Path, int Start, int Length);
    private sealed record GrantedDocument(int Index, string Id, string Revision, string Digest, Field[] Fields);

    internal async Task ObserveQueryAsync(RuntimeReferenceRun run, string location, RuntimeExecutionToolMaterial tool,
        RuntimeDirectQueryRead query, CancellationToken ct)
    {
        if (run.PrincipalId != query.Principal || run.Scope != ResourceScopeRef.Workspace(query.Workspace) ||
            tool.ScopeRef is not { } scope || tool.Uid is not { } uid || uid == Guid.Empty || tool.Generation is not { } generation ||
            tool.ProviderUid is not { } provider || provider == Guid.Empty || tool.ProviderGeneration is not { } providerGeneration)
            return;
        var id = tool.CanonicalToolId ?? tool.Id;
        var receipt = new SourceRead(query, new(scope, tool.Namespace, id[(id.LastIndexOf('/') + 1)..], uid, generation, provider, providerGeneration));
        var existing = await ReadBagAsync(run, ct);
        if (existing?.Entries.Any(entry => entry.Value.Origin == QueryRead && entry.Value.Location == location) == true)
            return; // A retry can seal a different ciphertext for the same verified page.
        await RegisterCoreAsync(run, [new(QueryRead, location, JsonSerializer.Serialize(receipt))], ct);
    }

    private async Task<RuntimeAuthorizedQueryPage?> ReadQueryAsync(RuntimeReferenceRun run, ReferenceBag bag, string location,
        CancellationToken ct)
    {
        var entry = bag.Entries.FirstOrDefault(e => e.Value.Location == location && e.Value.Origin == QueryRead);
        if (entry is null || queryAuthority is null) return null;
        var evidence = JsonSerializer.Deserialize<SourceRead>(entry.Value.Value)!;
        if (evidence.Read.Principal != run.PrincipalId || run.Scope != ResourceScopeRef.Workspace(evidence.Read.Workspace))
            return null;
        try
        {
            if (run.Execution is not { } execution)
                return await queryAuthority.ReadAsync(evidence.Read, evidence.Tool, ct);
            if (executionScopes is null || execution.ScopeRef != run.Scope || execution.AccessScopeRef != evidence.Read.Consumer ||
                execution.PrincipalId != run.PrincipalId || execution.TenantId != evidence.Read.Tenant) return null;
            await executionScopes.ValidateAsync(execution, ct);
            using var active = executionScopes.Enter(execution);
            return await queryAuthority.ReadAsync(evidence.Read, evidence.Tool, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    public async Task<bool> CanReadQueryCaptureAsync(RuntimeReferenceRun run, string location, CancellationToken ct)
    {
        try
        {
            var bag = await ReadBagAsync(run, ct);
            return bag is not null && await ReadQueryAsync(run, bag, location, ct) is not null;
        }
        catch (RuntimeGovernedOperationException exception) when (exception.Code == "reference_unavailable")
        {
            return false;
        }
    }

    internal async Task<(JsonElement Result, ModelInputQueryReceipt? Receipt)?> TryQualifyQueryAsync(RuntimeModelInputContext context,
        RuntimeExecutionToolMaterial tool, RuntimeGovernedModelToolResult result, int messageIndex, int contentIndex, CancellationToken ct)
    {
        var body = RuntimeReferenceJson.Property(result.Result, "result");
        if (RuntimeReferenceJson.Property(RuntimeReferenceJson.Property(body, "page"), "documents")
            is not { ValueKind: JsonValueKind.Array } documentsInResult) return null;
        // A look-alike envelope has no document authority. Do not feed its cursors or IDs to the ordinary matcher.
        (JsonElement Result, ModelInputQueryReceipt? Receipt)? unchanged = RuntimeReferenceJson.Property(body, "acquisitionUid") is not null &&
            RuntimeReferenceJson.Property(result.Result, "queryVersionUid") is not null ? (result.Result, null) : null;
        const ReferenceOrigin origin = ReferenceOrigin.ToolResults;
        var policy = context.Policy;
        var enabled = policy?.IssuanceEnabled == true && policy.Processors.Any(processor =>
            processor.Id == ReferencePolicyEvaluator.References && processor.Activation.Enabled && processor.Contexts[origin].Enabled);
        var required = enabled && policy!.Rules.Any(rule =>
            rule.Activation.Enabled && rule.Contexts[origin].Enabled && (rule.Activation.Locked || rule.Contexts[origin].Locked));
        bool canIssue = enabled && context.CanIssueReferences && context.ReferenceRun is not null;
        (JsonElement Result, ModelInputQueryReceipt? Receipt)? WithoutReceipt()
        {
            if (unchanged is not null && required && documentsInResult.GetArrayLength() > 0) throw Unavailable();
            return unchanged;
        }
        if (context.ReferenceRun is not { } run) return WithoutReceipt();
        var bag = await ReadBagAsync(run, ct);
        if (bag is null) return WithoutReceipt();
        var callId = RuntimeToolCallIdentity.FromModelCallId(result.CallId);
        var location = RuntimeDocumentReadCapture.Location(context.Agent, tool, context.StepExecutionId, callId, result.Result);
        if (!HasReceipt(location))
        {
            // A resumed sequential step has a new execution ID. Only a completed call from its
            // durable batch can identify the old step, and its result still has to match the receipt.
            if (context.ResumedQueryStep?.Invoke(tool, result.CallId) is not { } originalStep) return WithoutReceipt();
            location = RuntimeDocumentReadCapture.Location(context.Agent, tool, originalStep, callId, result.Result);
            if (!HasReceipt(location)) return WithoutReceipt();
        }
        var current = await ReadQueryAsync(run, bag, location, ct);
        if (current is null || !JsonElement.DeepEquals(current.Documents, documentsInResult))
            throw Unavailable();
        var receipt = new ModelInputQueryReceipt(run.RootRunId, location);
        if (!canIssue && !required) return (result.Result, receipt);

        var replacements = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < documentsInResult.GetArrayLength(); index++)
        {
            var document = documentsInResult[index];
            var content = document.GetProperty("value");
            var prefix = DocumentPath + index.ToString(CultureInfo.InvariantCulture) + "/value";
            var fields = new List<(Field Field, string RuleId)>();
            var strings = new Dictionary<string, string>(StringComparer.Ordinal);
            _ = await RuntimeReferenceJson.MapStringsAsync(content, current.RowSchema, (text, schema, path, token) =>
            {
                var fullPath = prefix + path;
                var hints = ReferencePresentationSchema.Resolve(tool, fullPath);
                var field = hints.Field == "auto" ? RuntimeReferenceJson.ReadString(schema, "x-agentstration.presentation") : hints.Field;
                IReadOnlyList<ReferenceMatch> matches;
                try
                {
                    matches = ReferenceMatcher.Analyze(text, policy!, origin, Presentation(field),
                        canIssue ? Presentation(hints.Binding) : ReferencePresentation.Value,
                        RuntimeReferenceJson.ReadString(schema, "format"), null, context.ReferenceBudget, token);
                }
                catch (ReferencePolicyException) { throw Unavailable(); }
                if (!canIssue && matches.Count != 0) throw RuntimeReferenceInputProcessor.RequiredReferenceUnavailable();
                if (!canIssue) return ValueTask.FromResult(text);
                foreach (var match in matches)
                {
                    if (fields.Count == 64) throw Capacity();
                    var key = path[(path.LastIndexOf('/') + 1)..];
                    if (key.Length is 0 or > 48 || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) ||
                        fields.Any(f => f.Field.Name == key))
                        key = "field-" + fields.Count.ToString(CultureInfo.InvariantCulture);
                    if (fields.Any(f => f.Field.Name == key)) throw Unavailable();
                    fields.Add((new(key, path, match.Start, match.Length), match.RuleId));
                }
                if (matches.Count == 0 && text.Contains("[[", StringComparison.Ordinal))
                    replacements[fullPath] = RuntimeReferenceStream.EscapeLiteral(text);
                if (!strings.TryAdd(path, text)) throw Unavailable();
                return ValueTask.FromResult(text);
            }, ct);
            if (fields.Count == 0) continue;
            var grant = new GrantedDocument(index, document.GetProperty("id").GetString()!,
                document.GetProperty("revision").GetString()!, Digest(content), fields.Select(f => f.Field).ToArray());
            var handle = (await RegisterCoreAsync(run, [new(QueryDocument, location, JsonSerializer.Serialize(grant))], ct, policy!.Limits))[0];
            var alias = handle[4..^2];
            foreach (var group in fields.GroupBy(field => field.Field.Path, StringComparer.Ordinal))
            {
                var raw = strings[group.Key];
                var text = new StringBuilder(raw.Length);
                var position = 0;
                foreach (var (field, ruleId) in group)
                {
                    text.Append(RuntimeReferenceStream.EscapeLiteral(raw[position..field.Start]));
                    var marker = $"[[d:{alias}/{field.Name}]]";
                    text.Append(marker);
                    context.Comparison?.Record(messageIndex, contentIndex, prefix + group.Key, ruleId, marker);
                    position = field.Start + field.Length;
                }
                replacements.Add(prefix + group.Key, text.Append(RuntimeReferenceStream.EscapeLiteral(raw[position..])).ToString());
            }
        }
        if (replacements.Count == 0) return (result.Result, receipt);
        var transformed = await RuntimeReferenceJson.MapStringsAsync(result.Result, null,
            (text, _, path, _) => ValueTask.FromResult(replacements.GetValueOrDefault(path, text)), ct);
        return (transformed, receipt);

        bool HasReceipt(string at) => bag.Entries.Any(e => e.Value.Location == at && e.Value.Origin == QueryRead);
    }

    private async Task<string?> ResolveQueryDocumentAsync(RuntimeReferenceRun run, ReferenceBag bag,
        RuntimeReferenceValue value, string name, CancellationToken ct)
    {
        var grant = JsonSerializer.Deserialize<GrantedDocument>(value.Value)!;
        var field = grant.Fields.SingleOrDefault(f => f.Name == name);
        if (field is null) return null;
        var page = await ReadQueryAsync(run, bag, value.Location, ct);
        if (page is null || grant.Index < 0 || grant.Index >= page.Documents.GetArrayLength()) return null;
        var document = page.Documents[grant.Index];
        if (RuntimeReferenceJson.ReadString(document, "id") != grant.Id ||
            RuntimeReferenceJson.ReadString(document, "revision") != grant.Revision ||
            !document.TryGetProperty("value", out var content) || Digest(content) != grant.Digest) return null;
        string? found = null;
        _ = await RuntimeReferenceJson.MapStringsAsync(content, null, (text, _, path, _) =>
        {
            if (path == field.Path && field.Start >= 0 && field.Length > 0 && field.Start <= text.Length - field.Length)
                found = text.Substring(field.Start, field.Length);
            return ValueTask.FromResult(text);
        }, ct);
        return found;
    }

    private static ReferencePresentation Presentation(string? value) => value switch
    {
        "reference" => ReferencePresentation.Reference,
        "value" => ReferencePresentation.Value,
        _ => ReferencePresentation.Auto
    };

    private static string Digest(JsonElement value) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
