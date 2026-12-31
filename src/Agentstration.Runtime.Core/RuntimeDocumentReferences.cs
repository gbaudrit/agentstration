using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed record RuntimeDocumentOccurrence(int Offset, string Name);

/// <summary>Exact native excerpt evidence. Contains no dictionary values or recipient list.</summary>
public sealed record RuntimeDocumentRead(
    Guid Tenant, Guid Workspace, Guid Principal, string SourceScope, string Namespace, string Source, Guid SourceUid,
    string Snapshot, Guid SnapshotUid, string ArtifactId, string Sha256, string MappingId, string RuleId,
    string JsonPointer, long Start, long End, RuntimeDocumentOccurrence[] Occurrences, bool CanDisclose);

public interface IRuntimeDocumentDisclosure
{
    Task<string?> ResolveAsync(RuntimeDocumentRead read, string fragment, Guid recipient,
        Guid? destinationTool, CancellationToken ct);
}

/// <summary>In-process evidence is collected only while the server dispatches one admitted Tool.
/// A transport payload, even a byte-for-byte copy, cannot create an observation.</summary>
public sealed class RuntimeDocumentReadCapture : IDisposable
{
    private static readonly AsyncLocal<RuntimeDocumentReadCapture?> Active = new();
    private readonly RuntimeDocumentReadCapture? previous = Active.Value;
    private readonly List<(JsonElement Result, RuntimeDocumentRead[] Reads, RuntimeDirectQueryRead? Query)> observations = [];
    private ToolExecutionContext? captureTool;

    private RuntimeDocumentReadCapture() => Active.Value = this;
    public static RuntimeDocumentReadCapture Begin() => new();
    public static bool IsActive => Active.Value is not null;

    internal static int StartToolCapture(ToolExecutionContext tool)
    {
        if (Active.Value is not { } target) return 0;
        lock (target.observations)
        {
            target.captureTool ??= tool;
            return target.observations.Count;
        }
    }

    internal static (bool Required, RuntimeQueryCaptureSource? Source) CaptureQuerySource(JsonElement output, int start)
    {
        if (Active.Value is not { } target) return (RuntimeReferenceRegistry.IsQueryResult(output), null);
        RuntimeDirectQueryRead[] queries;
        ToolExecutionContext? tool;
        bool observed;
        lock (target.observations)
        {
            var reads = target.observations.Skip(start).Where(read => read.Query is not null).ToArray();
            observed = reads.Length > 0;
            // A relay's nested invocation shares the outer, published Tool's authority.
            tool = target.captureTool;
            queries = reads.Where(read => JsonElement.DeepEquals(read.Result, output)).Select(read => read.Query!).ToArray();
        }
        if (!observed) return (RuntimeReferenceRegistry.IsQueryResult(output), null);
        if (tool is null || queries is not [var query] || string.IsNullOrEmpty(query.ProtectedPage) || query.Principal != tool.PrincipalId || query.Tenant != tool.TenantId
            || query.Workspace != tool.WorkspaceId?.Value || tool.ToolScopeRef is not { } scope
            || tool.ToolNamespace is not { } ns || tool.ToolUid is not { } uid || tool.ToolGeneration is not { } generation
            || tool.ToolProviderUid is not { } provider || tool.ToolProviderGeneration is not { } providerGeneration)
            return (true, null);
        var name = tool.ToolId[(tool.ToolId.LastIndexOf('/') + 1)..];
        return (true, new(query, new(scope, ns, name, uid, generation, provider, providerGeneration)));
    }

    public static void Observe(JsonElement result, RuntimeDocumentRead[] reads)
    {
        if (Active.Value is not { } target || reads.Length == 0) return;
        lock (target.observations) target.observations.Add((result, reads, null));
    }

    public static void ObserveDirectQuery(JsonElement result, RuntimeDirectQueryRead query)
    {
        if (Active.Value is not { } target) return;
        lock (target.observations) target.observations.Add((result, [], query));
    }

    public async Task CompleteAsync(RuntimeReferenceRegistry? registry, RuntimeReferenceRun run,
        RuntimeExecutionAgentMaterial agent, RuntimeExecutionToolMaterial tool, Guid? stepId, Guid callId,
        JsonElement? output, CancellationToken ct)
    {
        if (registry is null || output is not { } result) return;
        RuntimeDocumentRead[] reads;
        RuntimeDirectQueryRead? query;
        lock (observations)
        {
            if (observations.Count != 1) return;
            var expected = observations[0].Result;
            // The server can shorten precisely the continuation handle before handing the result to AWP.
            if (observations[0].Query is not null && tool.UsesDataSourceQueryCursor &&
                RuntimeReferenceJson.ReadString(expected, "nextCursor") is not null &&
                RuntimeReferenceJson.ReadString(result, "nextCursor") is { Length: 24 } handle &&
                handle.StartsWith("p_", StringComparison.Ordinal))
            {
                var presented = JsonNode.Parse(expected.GetRawText())!.AsObject();
                presented["nextCursor"] = handle;
                expected = JsonSerializer.SerializeToElement(presented);
            }
            if (!JsonElement.DeepEquals(result, expected)) return;
            reads = observations[0].Reads;
            query = observations[0].Query;
        }
        var location = Location(agent, tool, stepId, callId, result);
        if (query is null) await registry.ObserveAsync(run, location, reads, ct);
        else if (!string.IsNullOrEmpty(query.ProtectedPage)) await registry.ObserveQueryAsync(run, location, tool, query, ct);
    }

    internal static string Location(RuntimeExecutionAgentMaterial agent, RuntimeExecutionToolMaterial tool,
        Guid? stepId, Guid callId, JsonElement result) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new { agent.ParticipantId, agent.RevisionUid, tool.Id, tool.Uid, tool.Generation, stepId, callId, result })));

    public void Dispose()
    {
        if (Active.Value == this) Active.Value = previous;
        GC.SuppressFinalize(this);
    }
}

public sealed partial class RuntimeReferenceRegistry
{
    private const string Excerpt = "@native-excerpt";
    private const string Document = "@issued-document";

    internal Task<IReadOnlyList<string>> ObserveAsync(RuntimeReferenceRun run, string location,
        IReadOnlyList<RuntimeDocumentRead> reads, CancellationToken ct) =>
        RegisterCoreAsync(run, reads.Where(r => r.Principal == run.PrincipalId && run.Scope == ResourceScopeRef.Workspace(r.Workspace))
            .Select(r => new RuntimeReferenceValue(Excerpt, location, JsonSerializer.Serialize(r))).ToArray(), ct);

    internal async Task<JsonElement?> TryQualifyAsync(RuntimeModelInputContext context,
        RuntimeExecutionToolMaterial tool, RuntimeGovernedModelToolResult result, CancellationToken ct)
    {
        if (context.ReferenceRun is not { } run || !result.Result.GetRawText().Contains("[[d:", StringComparison.Ordinal))
            return null;
        var location = RuntimeDocumentReadCapture.Location(context.Agent, tool, context.StepExecutionId,
            RuntimeToolCallIdentity.FromModelCallId(result.CallId), result.Result);
        var bag = await ReadBagAsync(run, ct);
        if (bag is null) return null;
        var reads = bag.Entries.Where(entry => entry.Value.Origin == Excerpt && entry.Value.Location == location)
            .Select(entry => JsonSerializer.Deserialize<RuntimeDocumentRead>(entry.Value.Value)!).ToArray();
        if (reads.Length == 0) return null;
        var policy = context.Policy;
        var processor = policy?.Processors.SingleOrDefault(p => p.Id == ReferencePolicyEvaluator.References);
        const ReferenceOrigin origin = ReferenceOrigin.Knowledge;
        var enabled = context.CanIssueReferences && policy?.IssuanceEnabled == true && processor?.Activation.Enabled == true && processor.Contexts[origin].Enabled;
        return await RuntimeReferenceJson.MapStringsAsync(result.Result, tool.OutputSchema, async (text, _, pointer, token) =>
        {
            var matches = reads.Where(read => read.JsonPointer == pointer).ToArray();
            if (matches.Length != 1) return RuntimeReferenceStream.EscapeLiteral(text);
            var read = matches[0];
            var rule = policy?.Rules.SingleOrDefault(r => r.Rule.Id == read.RuleId);
            var issue = enabled && rule?.Activation.Enabled == true && rule.Contexts[origin].Enabled;
            var rendered = new StringBuilder(text.Length);
            var position = 0;
            string? alias = null;
            foreach (var occurrence in read.Occurrences)
            {
                var literal = $"[[d:/{occurrence.Name}]]";
                if (occurrence.Offset < position || occurrence.Offset > text.Length ||
                    !text.AsSpan(occurrence.Offset).StartsWith(literal, StringComparison.Ordinal)) throw Unavailable();
                rendered.Append(text, position, occurrence.Offset - position);
                if (issue)
                {
                    if (alias is null)
                    {
                        var id = await RegisterCoreAsync(run,
                            [new(Document, location, JsonSerializer.Serialize(read))], token);
                        alias = id[0][4..^2];
                    }
                    rendered.Append(System.Globalization.CultureInfo.InvariantCulture, $"[[d:{alias}/{occurrence.Name}]]");
                }
                else rendered.Append(RuntimeReferenceDelivery.UnavailableValue);
                position = occurrence.Offset + literal.Length;
            }
            return rendered.Append(text, position, text.Length - position).ToString();
        }, ct);
    }

    public async Task<string?> ResolveDocumentAsync(RuntimeReferenceRun run, string reference, Guid recipient,
        Guid? destinationTool, CancellationToken ct)
    {
        if (reference.Length is < 34 or > 97 || reference[32] != '/' ||
            !Guid.TryParseExact(reference.AsSpan(0, 32), "N", out _) || recipient != run.PrincipalId) return null;
        var bag = await ReadBagAsync(run, ct);
        var value = bag?.Entries.SingleOrDefault(e => e.Alias == reference[..32])?.Value;
        if (value?.Origin == QueryDocument && bag is not null)
            return await ResolveQueryDocumentAsync(run, bag, value, reference[33..], ct);
        if (documents is null || value?.Origin != Document) return null;
        var read = JsonSerializer.Deserialize<RuntimeDocumentRead>(value.Value);
        var fragment = reference[33..];
        if (read is not { CanDisclose: true } || read.Principal != run.PrincipalId ||
            run.Scope != ResourceScopeRef.Workspace(read.Workspace) || !read.Occurrences.Any(o => o.Name == fragment)) return null;
        if (run.Execution is not { } execution)
            return await documents.ResolveAsync(read, fragment, recipient, destinationTool, ct);
        // Only server-authorized assignment material can enter a scope. A document alias supplies no credentials.
        if (executionScopes is null || execution.ScopeRef != run.Scope || execution.AccessScopeRef != run.Scope ||
            execution.PrincipalId != recipient || execution.TenantId != read.Tenant) return null;
        await executionScopes.ValidateAsync(execution, ct);
        using var active = executionScopes.Enter(execution);
        return await documents.ResolveAsync(read, fragment, recipient, destinationTool, ct);
    }
}
