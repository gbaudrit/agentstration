using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial record RuntimeModelInputContext
{
    public RuntimeReferenceRun? ReferenceRun { get; init; }
    internal bool CanIssueReferences { get; init; } = true;
    internal ReferenceMatchBudget? ReferenceBudget { get; init; }
    internal Func<RuntimeExecutionToolMaterial, string, Guid?>? ResumedQueryStep { get; init; }
    public ReferenceOrigin UserMessageOrigin { get; init; } = ReferenceOrigin.UserMessages;
}

public sealed partial class RuntimeReferenceInputProcessor(RuntimeReferenceRegistry registry) : IRuntimeModelInputProcessor
{
    public string Id => ReferencePolicyEvaluator.References;
    public int Order => 100;

    [GeneratedRegex(@"\\?\[\[v:[a-f0-9]{32}\]\]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ValueHandles();

    public async ValueTask<RuntimeModelInput> ProcessAsync(RuntimeModelInput input, RuntimeModelInputContext context,
        CancellationToken cancellationToken)
    {
        var policy = context.Policy;
        var run = context.ReferenceRun;
        var processor = policy?.Processors.Single(item => item.Id == Id);
        var active = policy?.IssuanceEnabled == true && processor?.Activation.Enabled == true;
        var canIssue = active && run is not null && context.CanIssueReferences;
        var required = active ? policy!.Rules.Where(ModelInputOverridePolicy.IsRequired)
            .SelectMany(rule => rule.Contexts.Where(pair => pair.Value.Enabled && (rule.Activation.Locked || pair.Value.Locked))
                .Select(pair => pair.Key)).ToHashSet() : [];
        var budget = active ? new ReferenceMatchBudget(policy!.Limits.MatchTimeoutMilliseconds, cancellationToken) : null;
        context = context with { ReferenceBudget = budget };
        var observation = context.Comparison;
        observation?.Begin(input, canIssue, policy?.Revision ?? "");

        bool ShouldMatch(ReferenceOrigin origin) => active && processor!.Contexts[origin].Enabled
            && (canIssue || required.Contains(origin));
        var toolNames = context.Agent.Tools.ToLookup(tool => tool.Name, StringComparer.Ordinal);
        var calls = new Dictionary<string, RuntimeExecutionToolMaterial?>(StringComparer.Ordinal);
        var messages = input.Messages.ToArray();
        for (var messageIndex = 0; messageIndex < messages.Length; messageIndex++)
        {
            var message = messages[messageIndex];
            var contents = message.Contents.ToArray();
            for (var contentIndex = 0; contentIndex < contents.Length; contentIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var content = contents[contentIndex];
                var location = $"{context.RunId}/{context.Agent.ParticipantId}/{messageIndex}/{contentIndex}";
                if (content is RuntimeGovernedModelToolCall call && message.Role == RuntimeMessageRole.Assistant)
                {
                    var candidates = toolNames[call.Name];
                    calls[call.CallId] = candidates.Count() == 1 && !calls.ContainsKey(call.CallId) ? candidates.First() : null;
                }
                else if (content is RuntimeGovernedModelText text
                    && message.Role is RuntimeMessageRole.User or RuntimeMessageRole.Assistant)
                {
                    var user = message.Role == RuntimeMessageRole.User;
                    var schema = user ? context.Agent.InputSchema : null;
                    var origin = user ? context.UserMessageOrigin : ReferenceOrigin.History;
                    if (!ShouldMatch(origin)) continue;
                    if (TryReadStructuredInput(text.Text, schema, policy!.Limits.MaximumInputLength) is { } inputValue)
                    {
                        var rewritten = await RuntimeReferenceJson.MapStringsAsync(inputValue, schema,
                            async (value, leaf, pointer, _) => await RewriteTextAsync(value, leaf, origin, pointer, location, (messageIndex, contentIndex)),
                            cancellationToken);
                        contents[contentIndex] = new RuntimeGovernedModelText(rewritten.GetRawText());
                    }
                    else
                    {
                        contents[contentIndex] = new RuntimeGovernedModelText(await RewriteTextAsync(text.Text, schema,
                            origin, "", location, (messageIndex, contentIndex)));
                    }
                }
                else if (message.Role == RuntimeMessageRole.Tool)
                {
                    if (content is RuntimeGovernedModelToolResult direct && calls.GetValueOrDefault(direct.CallId) is { } directSource &&
                        await registry.TryQualifyQueryAsync(context, directSource, direct, messageIndex, contentIndex, cancellationToken) is { } transformed)
                    {
                        if (transformed.Receipt is { } receipt) observation?.RequireQueryReceipt(messageIndex, contentIndex, receipt);
                        else observation?.Exclude(messageIndex, contentIndex);
                        contents[contentIndex] = direct with
                        {
                            Result = transformed.Result,
                            RequiresQuerySource = true,
                            QueryReceipt = transformed.Receipt
                        };
                        continue;
                    }
                    if (content is RuntimeGovernedModelToolResult native && calls.GetValueOrDefault(native.CallId) is { } source &&
                        await registry.TryQualifyAsync(context, source, native, cancellationToken) is { } qualified)
                    {
                        observation?.Exclude(messageIndex, contentIndex);
                        contents[contentIndex] = native with { Result = qualified };
                        continue;
                    }
                    if (content is not RuntimeGovernedModelToolResult result
                        || !calls.TryGetValue(result.CallId, out var tool) || !HasOrdinaryOutput(tool, result.Result))
                    {
                        if (content is RuntimeGovernedModelToolResult governed && calls.GetValueOrDefault(governed.CallId)
                            is { UsesDataSourceQueryCursor: true, KnowledgeDataSource: null })
                            contents[contentIndex] = governed with { RequiresQuerySource = true };
                        observation?.Exclude(messageIndex, contentIndex);
                        continue;
                    }
                    if (!ShouldMatch(ReferenceOrigin.ToolResults)) continue;
                    var value = await RuntimeReferenceJson.MapStringsAsync(result.Result, tool!.OutputSchema,
                        async (textValue, schema, pointer, _) => await RewriteTextAsync(textValue, schema,
                            ReferenceOrigin.ToolResults, pointer, $"{location}/{result.CallId}", (messageIndex, contentIndex), tool), cancellationToken);
                    contents[contentIndex] = result with { Result = value };
                }
            }
            messages[messageIndex] = message with { Contents = contents };
        }

        var prepared = input.PreparedContext.ToArray();
        if (ShouldMatch(ReferenceOrigin.ContextProviders))
        {
            for (var index = 0; index < prepared.Length && index < context.Agent.ContextPreparations.Count; index++)
            {
                var preparation = context.Agent.ContextPreparations[index];
                if (!HasOrdinaryOutput(preparation.Tool)) continue;
                prepared[index] = await RewriteTextAsync(prepared[index], null, ReferenceOrigin.ContextProviders,
                    "", $"{context.RunId}/context/{preparation.Digest}", null);
            }
        }

        var updated = input with { Messages = messages, PreparedContext = prepared };
        observation?.End(updated);
        return updated;

        async ValueTask<string> RewriteTextAsync(string value, JsonElement? schema, ReferenceOrigin origin,
            string pointer, string baseLocation, (int Message, int Content)? point, RuntimeExecutionToolMaterial? toolMaterial = null)
        {
            var preferences = toolMaterial is null
                ? (Field: RuntimeReferenceJson.ReadString(schema, "x-agentstration.presentation"), Binding: "auto")
                : ReferencePresentationSchema.Resolve(toolMaterial, pointer);
            var presentation = ReadPresentation(preferences.Field);
            var binding = ReadPresentation(preferences.Binding);
            var format = RuntimeReferenceJson.ReadString(schema, "format");
            IReadOnlyList<ReferenceMatch> matches;
            try
            {
                matches = ReferenceMatcher.Analyze(value, policy!, origin, presentation,
                    canIssue ? binding : ReferencePresentation.Value, format, null, budget, cancellationToken);
            }
            catch (ReferencePolicyException) when (binding != ReferencePresentation.Reference
                && (binding == ReferencePresentation.Value || presentation != ReferencePresentation.Reference)
                && !required.Contains(origin))
            {
                if (point is { } excluded) observation?.Exclude(excluded.Message, excluded.Content);
                return await EscapeLiteralAsync(value, origin);
            }
            catch (ReferencePolicyException failure)
            {
                throw new RuntimeGovernedOperationException(failure.Code, "The model input could not be processed safely.");
            }
            if (!canIssue && matches.Count != 0) throw RequiredReferenceUnavailable();
            if (matches.Count == 0) return canIssue ? await EscapeLiteralAsync(value, origin) : value;
            var handles = await registry.RegisterAsync(run!, matches.Select(match => new RuntimeReferenceValue(
                origin.ToString(), $"{baseLocation}{pointer}/{match.Start}", value.Substring(match.Start, match.Length)))
                .ToArray(), cancellationToken, policy!.Limits);
            var rendered = new StringBuilder(value.Length);
            var start = 0;
            for (var index = 0; index < matches.Count; index++)
            {
                var match = matches[index];
                rendered.Append(await EscapeLiteralAsync(value[start..match.Start], origin));
                rendered.Append(handles[index]);
                if (point is { } part) observation?.Record(part.Message, part.Content, pointer, match.RuleId, handles[index]);
                start = match.Start + match.Length;
            }
            rendered.Append(await EscapeLiteralAsync(value[start..], origin));
            return rendered.ToString();
        }

        async ValueTask<string> EscapeLiteralAsync(string value, ReferenceOrigin origin)
        {
            if (origin != ReferenceOrigin.History || run is null || !value.Contains("[[v:", StringComparison.Ordinal))
                return RuntimeReferenceStream.EscapeLiteral(value);

            StringBuilder? result = null;
            var start = 0;
            foreach (Match match in ValueHandles().Matches(value))
            {
                if (match.Value[0] == '\\') continue;
                if (await registry.ResolveAsync(run, match.Value[4..^2], cancellationToken) is null) continue;
                result ??= new StringBuilder(value.Length);
                result.Append(RuntimeReferenceStream.EscapeLiteral(value[start..match.Index])).Append(match.Value);
                start = match.Index + match.Length;
            }
            return result is null ? RuntimeReferenceStream.EscapeLiteral(value)
                : result.Append(RuntimeReferenceStream.EscapeLiteral(value[start..])).ToString();
        }
    }

    internal static RuntimeGovernedOperationException RequiredReferenceUnavailable() =>
        new("required_reference_unavailable", "The model input could not be processed safely with the current output contract.");

    private static JsonElement? TryReadStructuredInput(string text, JsonElement? schema, int maximumLength)
    {
        if (RuntimeReferenceJson.ReadString(schema, "type") is not ("object" or "array")
            || text.Length > maximumLength) return null;
        try
        {
            var value = JsonSerializer.Deserialize<JsonElement>(text);
            return value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? value : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasOrdinaryOutput(RuntimeExecutionToolMaterial? tool, JsonElement? result = null) => tool is
    { KnowledgeDataSource: null, BoundExposure: null, UsesDataSourceQueryCursor: false }
        && tool.ProviderId != RuntimeArtifactProcessingTools.Provider
        && !IsKnowledgeAccess(RuntimeReferenceJson.Property(tool.OutputSchema, "properties"))
        && !IsKnowledgeAccess(result);

    // Published Knowledge relays can be ordinary Tool bindings, including after a checkpoint.
    // Recognizing their envelope only excludes it from generic matching. The explicit read paths
    // above are the sole authority to qualify a document field or an excerpt.
    private static bool IsKnowledgeAccess(JsonElement? envelope) =>
        RuntimeReferenceJson.Property(envelope, "sourceUid") is not null &&
        RuntimeReferenceJson.Property(envelope, "state") is not null &&
        RuntimeReferenceJson.Property(envelope, "documentPage") is not null;

    private static ReferencePresentation ReadPresentation(string? value) => value switch
    {
        "reference" => ReferencePresentation.Reference,
        "value" => ReferencePresentation.Value,
        _ => ReferencePresentation.Auto
    };
}
