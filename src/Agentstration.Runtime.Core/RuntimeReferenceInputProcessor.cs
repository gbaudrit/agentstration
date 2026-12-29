using System.Text;
using System.Text.Json;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial record RuntimeModelInputContext
{
    public RuntimeReferenceRun? ReferenceRun { get; init; }
    public ReferenceOrigin UserMessageOrigin { get; init; } = ReferenceOrigin.UserMessages;
}

public sealed class RuntimeReferenceInputProcessor(RuntimeReferenceRegistry registry) : IRuntimeModelInputProcessor
{
    public string Id => ReferencePolicyEvaluator.References;
    public int Order => 100;

    public async ValueTask<RuntimeModelInput> ProcessAsync(RuntimeModelInput input, RuntimeModelInputContext context,
        CancellationToken cancellationToken)
    {
        var policy = context.Policy;
        var run = context.ReferenceRun;
        var enabled = policy?.IssuanceEnabled == true && run is not null;
        var observation = context.Comparison;
        observation?.Begin(input, enabled, policy?.Revision ?? "");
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
                else if (content is RuntimeGovernedModelText text && message.Role == RuntimeMessageRole.User
                    && enabled && run is not null)
                {
                    var schema = context.Agent.InputSchema;
                    contents[contentIndex] = new RuntimeGovernedModelText(await RewriteTextAsync(text.Text, schema,
                        context.UserMessageOrigin, "", location));
                }
                else if (message.Role == RuntimeMessageRole.Tool)
                {
                    if (content is not RuntimeGovernedModelToolResult result
                        || !calls.TryGetValue(result.CallId, out var tool) || !HasOrdinaryOutput(tool))
                    {
                        observation?.Exclude(messageIndex, contentIndex);
                        continue;
                    }
                    if (!enabled || run is null) continue;
                    var value = await RuntimeReferenceJson.MapStringsAsync(result.Result, tool!.OutputSchema,
                        async (textValue, schema, pointer, _) => await RewriteTextAsync(textValue, schema,
                            ReferenceOrigin.ToolResults, pointer, $"{location}/{result.CallId}", tool), cancellationToken);
                    contents[contentIndex] = result with { Result = value };
                }

                async ValueTask<string> RewriteTextAsync(string value, JsonElement? schema, ReferenceOrigin origin,
                    string pointer, string baseLocation, RuntimeExecutionToolMaterial? toolMaterial = null)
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
                        matches = ReferenceMatcher.Match(value, policy!, origin, presentation, binding,
                            format: format, cancellationToken: cancellationToken);
                    }
                    catch (ReferencePolicyException) when (binding != ReferencePresentation.Reference
                        && (binding == ReferencePresentation.Value || presentation != ReferencePresentation.Reference)
                        && !policy!.Rules.Any(rule => rule.Activation.Enabled && rule.Contexts[origin].Enabled
                            && (rule.Activation.Locked || rule.Contexts[origin].Locked)))
                    {
                        observation?.Exclude(messageIndex, contentIndex);
                        return RuntimeReferenceStream.EscapeLiteral(value);
                    }
                    catch (ReferencePolicyException failure)
                    {
                        throw new RuntimeGovernedOperationException(failure.Code, "The model input could not be processed safely.");
                    }
                    if (matches.Count == 0) return RuntimeReferenceStream.EscapeLiteral(value);
                    var handles = await registry.RegisterAsync(run!, matches.Select(match => new RuntimeReferenceValue(
                        origin.ToString(), $"{baseLocation}{pointer}/{match.Start}", value.Substring(match.Start, match.Length)))
                        .ToArray(), cancellationToken);
                    var rendered = new StringBuilder(value.Length);
                    var start = 0;
                    for (var index = 0; index < matches.Count; index++)
                    {
                        var match = matches[index];
                        rendered.Append(RuntimeReferenceStream.EscapeLiteral(value[start..match.Start]));
                        rendered.Append(handles[index]);
                        observation?.Record(messageIndex, contentIndex, pointer, match.RuleId, handles[index]);
                        start = match.Start + match.Length;
                    }
                    rendered.Append(RuntimeReferenceStream.EscapeLiteral(value[start..]));
                    return rendered.ToString();
                }
            }
            messages[messageIndex] = message with { Contents = contents };
        }

        var updated = input with { Messages = messages };
        observation?.End(updated);
        return updated;
    }

    private static bool HasOrdinaryOutput(RuntimeExecutionToolMaterial? tool) => tool is
        { KnowledgeDataSource: null, BoundExposure: null, UsesDataSourceQueryCursor: false }
        && tool.ProviderId != RuntimeArtifactProcessingTools.Provider;

    private static ReferencePresentation ReadPresentation(string? value) => value switch
    {
        "reference" => ReferencePresentation.Reference,
        "value" => ReferencePresentation.Value,
        _ => ReferencePresentation.Auto
    };
}
