using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed partial record RuntimeModelInputContext
{
    public RuntimeModelInputObservation? Comparison { get; init; }
}

/// <summary>One call's optional observation. Only the reference processor knows its exact input,
/// exclusions and matches. Nothing here writes a capture or resolves a value.</summary>
public sealed class RuntimeModelInputObservation(RuntimeExecutionOptions options, int maximumLength)
{
    private const int MaximumParts = 512;
    private readonly Dictionary<(int Message, int Content), ModelInputComparisonPart> entries = [];
    private readonly Dictionary<(int Message, int Content), List<ModelInputChange>> changes = [];
    private int remaining;
    private bool enabled, partial, started;
    private ModelInputCaptureLimit? captureLimit;
    private string policyRevision = string.Empty;

    public ModelInputComparison? Snapshot { get; private set; }

    public void Begin(RuntimeModelInput input, bool enabled, string revision)
    {
        if (started || !options.PersistModelInputBeforeReplacement) return;
        started = true;
        this.enabled = enabled;
        policyRevision = revision;
        partial = input.PreparedContext.Count > 0;
        remaining = maximumLength;
        for (var m = 0; m < input.Messages.Count; m++)
        {
            var message = input.Messages[m];
            for (var c = 0; c < message.Contents.Count; c++)
            {
                var value = message.Contents[c];
                string text;
                string? callId = null;
                if (options.PersistModelPrompt && value is RuntimeGovernedModelText content)
                    text = content.Text;
                else if (options.PersistToolResponses is true && message.Role == RuntimeMessageRole.Tool
                    && value is RuntimeGovernedModelToolResult result)
                {
                    callId = result.CallId;
                    text = result.Result.GetRawText();
                }
                else
                {
                    partial = true;
                    continue;
                }

                // Keep whole parts only. A sliced JSON value or alias would be misleading.
                if (!Reserve(1L + text.Length + (callId?.Length ?? 0))) return;
                if (entries.Count >= MaximumParts)
                {
                    captureLimit = new(ModelInputCaptureLimitKind.ObservedPartCount, MaximumParts);
                    return;
                }
                entries.Add((m, c), new(m, c, message.Role.ToString(), callId, text, string.Empty, []));
            }
        }
    }

    public void Record(int messageIndex, int contentIndex, string path, string ruleId, string alias)
    {
        var key = (messageIndex, contentIndex);
        if (!entries.ContainsKey(key)) return;
        if (!Reserve(1L + path.Length + ruleId.Length + alias.Length)) return;
        if (!changes.TryGetValue(key, out var matches)) changes.Add(key, matches = []);
        matches.Add(new(path, ruleId, alias));
    }

    internal void RequireQueryReceipt(int messageIndex, int contentIndex, ModelInputQueryReceipt receipt)
    {
        var key = (messageIndex, contentIndex);
        if (entries.TryGetValue(key, out var entry)) entries[key] = entry with { QueryReceipt = receipt };
    }

    public void Exclude(int messageIndex, int contentIndex)
    {
        entries.Remove((messageIndex, contentIndex));
        changes.Remove((messageIndex, contentIndex));
        partial = true;
    }

    public void End(RuntimeModelInput result)
    {
        if (!started || Snapshot is not null) return;
        List<ModelInputComparisonPart> parts = [];
        foreach (var (key, entry) in entries)
        {
            var content = result.Messages.ElementAtOrDefault(key.Message)?.Contents.ElementAtOrDefault(key.Content);
            var after = content switch
            {
                RuntimeGovernedModelText text when entry.ToolCallId is null => text.Text,
                RuntimeGovernedModelToolResult tool when tool.CallId == entry.ToolCallId => tool.Result.GetRawText(),
                _ => null
            };
            if (after is null) { partial = true; continue; }
            parts.Add(entry with { Sent = after, Changes = changes.TryGetValue(key, out var list) ? list.ToArray() : [] });
        }

        Snapshot = new(Guid.Empty, null, enabled, policyRevision, partial, captureLimit is not null, false, parts)
        {
            CaptureLimits = captureLimit is { } limit ? [limit] : []
        };
    }

    private bool Reserve(long size)
    {
        if (size > remaining)
        {
            captureLimit ??= new(ModelInputCaptureLimitKind.ObservationLength, maximumLength);
            return false;
        }
        remaining -= (int)size;
        return true;
    }
}
