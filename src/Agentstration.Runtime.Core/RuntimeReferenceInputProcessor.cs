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
        var messages = input.Messages.ToArray();
        for (var messageIndex = 0; messageIndex < messages.Length; messageIndex++)
        {
            var message = messages[messageIndex];
            var contents = message.Contents.ToArray();
            for (var contentIndex = 0; contentIndex < contents.Length; contentIndex++)
            {
                if (contents[contentIndex] is not RuntimeGovernedModelText text || message.Role != RuntimeMessageRole.User)
                {
                    if (message.Role == RuntimeMessageRole.Tool) observation?.Exclude(messageIndex, contentIndex);
                    continue;
                }
                if (!enabled || run is null || policy is null) continue;

                var location = $"{context.RunId}/{context.Agent.ParticipantId}/{messageIndex}/{contentIndex}";
                var schema = context.Agent.InputSchema;
                var presentation = ReadPresentation(schema);
                var format = ReadString(schema, "format");
                IReadOnlyList<ReferenceMatch> matches;
                try
                {
                    matches = ReferenceMatcher.Match(text.Text, policy, context.UserMessageOrigin,
                        presentation, format: format, cancellationToken: cancellationToken);
                }
                catch (ReferencePolicyException failure)
                {
                    throw new RuntimeGovernedOperationException(failure.Code, "The model input could not be processed safely.");
                }
                var handles = await registry.RegisterAsync(run, matches.Select(match => new RuntimeReferenceValue(
                    context.UserMessageOrigin.ToString(), $"{location}/{match.Start}", text.Text.Substring(match.Start, match.Length)))
                    .ToArray(), cancellationToken);
                var rendered = new StringBuilder(text.Text.Length);
                var start = 0;
                for (var index = 0; index < matches.Count; index++)
                {
                    var match = matches[index];
                    rendered.Append(RuntimeReferenceStream.EscapeLiteral(text.Text[start..match.Start]));
                    rendered.Append(handles[index]);
                    observation?.Record(messageIndex, contentIndex, "", match.RuleId, handles[index]);
                    start = match.Start + match.Length;
                }
                rendered.Append(RuntimeReferenceStream.EscapeLiteral(text.Text[start..]));
                contents[contentIndex] = new RuntimeGovernedModelText(rendered.ToString());
            }
            messages[messageIndex] = message with { Contents = contents };
        }

        var updated = input with { Messages = messages };
        observation?.End(updated);
        return updated;
    }

    private static ReferencePresentation ReadPresentation(JsonElement? schema) =>
        ReadString(schema, "x-agentstration.presentation") switch
        {
            "reference" => ReferencePresentation.Reference,
            "value" => ReferencePresentation.Value,
            _ => ReferencePresentation.Auto
        };

    private static string? ReadString(JsonElement? schema, string name) =>
        schema is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
