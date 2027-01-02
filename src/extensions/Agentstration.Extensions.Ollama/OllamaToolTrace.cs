using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Microsoft.Extensions.AI;

namespace Agentstration.Extensions.Ollama;

internal sealed class OllamaToolTrace : IDisposable
{
    private const int ListLimit = 128;
    private const int RequestLimit = 2 * 1024 * 1024;
    private readonly AsyncLocal<OllamaToolTrace?> current;
    private readonly OllamaToolLog? log;
    private readonly long startedTimestamp = Stopwatch.GetTimestamp();
    private long? firstUsefulContent;
    internal AepUsage? NativeUsage { get; private set; }
    private readonly OllamaToolTrace? previous;
    private readonly DateTimeOffset started = DateTimeOffset.UtcNow;
    private readonly string? traceId = Activity.Current?.TraceId.ToString();
    private readonly string model;
    private readonly bool streaming;
    private readonly string[] offered;
    private readonly string[] resultIds;
    private readonly string[] priorCallIds;
    private readonly List<string> nativeNames = [];
    private readonly List<object> nativeCallDetails = [];
    private int nativeArgumentBytes;
    private readonly List<string> mappedNames = [];
    private readonly List<string> aepIds = [];
    private object? nativeRequest;
    private int nativeCalls;
    private int nonObjectArguments;
    private bool toolCallsField;
    private int mappedCalls;
    private int aepCalls;
    private bool nativeDone;
    private bool providerError;
    private bool hasThinking;
    private bool hasText;
    private bool textToolTag;
    private string tail = string.Empty;
    private string? nativeFinish;
    private string? finish;
    private long? inputTokens;
    private long? outputTokens;
    internal bool Incomplete { get; set; }
    internal string Status { get; set; } = "interrupted";

    internal OllamaToolTrace(AsyncLocal<OllamaToolTrace?> current, OllamaToolLog? log, AepChatRequest request, bool streaming)
    {
        this.current = current;
        this.log = log;
        this.streaming = streaming;
        model = Label(request.Model);
        previous = current.Value;
        current.Value = this;
        offered = log is null ? [] : (request.Tools ?? []).Take(ListLimit).Select(t => t.Name).ToArray();
        var history = request.Messages.SelectMany(m => m.Contents);
        priorCallIds = log is null ? [] : history.Select(c => c.ToolCall).OfType<AepToolCall>()
            .TakeLast(ListLimit).Select(c => Label(c.Id)).ToArray();
        resultIds = log is null ? [] : history.Select(c => c.ToolResult)
            .OfType<AepToolResult>().TakeLast(ListLimit).Select(r => Label(r.CallId)).ToArray();
    }

    private static string Label(string? value) => value is null ? "<missing>" : value.Length > 256 ? value[..256] : value;

    // A generated function name is arbitrary model output until it matches an offered tool.
    private string ResponseName(string? name) =>
        name is null ? "<missing>" : offered.Contains(name, StringComparer.Ordinal) ? Label(name) : "<unknown>";

    private static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) ? item : default;

    private static string? Text(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static JsonElement? Capture(JsonElement value) => value.ValueKind == JsonValueKind.Undefined ? null : value.Clone();
    private static long? Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    internal async Task ReadRequestAsync(HttpContent? content, CancellationToken token)
    {
        // OllamaSharp sends a buffered StringContent. Never consume a one-shot request body.
        if (log is null) return;
        if (content is not StringContent || content.Headers.ContentLength is not (<= RequestLimit))
        {
            Incomplete = true;
            return;
        }
        try
        {
            using var json = JsonDocument.Parse(await content.ReadAsByteArrayAsync(token));
            var body = json.RootElement;
            var options = Field(body, "options");
            var think = Field(body, "think");
            var tools = new List<object>();
            var roles = new List<string?>();
            var messageLengths = new List<int>();
            var system = new List<string?>();
            List<object>? messages = log.Options.IncludeMessages ? [] : null;
            var toolCalls = new List<object>();
            var toolResults = new List<object>();
            var argumentSets = new List<(string? Name, JsonElement Arguments)>();
            var resultSets = new Dictionary<string, int>(StringComparer.Ordinal);
            var definitions = Field(body, "tools");
            if (definitions.ValueKind == JsonValueKind.Array)
            {
                if (definitions.GetArrayLength() > ListLimit) Incomplete = true;
                foreach (var tool in definitions.EnumerateArray().Take(ListLimit))
                {
                    var fn = Field(tool, "function");
                    var schema = Field(fn, "parameters");
                    tools.Add(new
                    {
                        name = Text(Field(fn, "name")),
                        description = log.Options.IncludeToolSchemas ? Text(Field(fn, "description")) : null,
                        parameters = log.Options.IncludeToolSchemas && schema.ValueKind == JsonValueKind.Object
                            ? (JsonElement?)schema.Clone() : null
                    });
                }
            }
            foreach (var message in body.GetProperty("messages").EnumerateArray())
            {
                var role = Text(Field(message, "role"));
                if (roles.Count < ListLimit)
                {
                    var messageIndex = roles.Count;
                    var text = Text(Field(message, "content"));
                    roles.Add(role);
                    messageLengths.Add(text?.Length ?? 0);
                    var toolCallId = Text(Field(message, "tool_call_id"));
                    var toolName = Text(Field(message, "tool_name"));
                    messages?.Add(new { role, content = text, tool_call_id = toolCallId, tool_name = toolName });
                    var calls = Field(message, "tool_calls");
                    if (calls.ValueKind == JsonValueKind.Array)
                    {
                        var remaining = ListLimit - toolCalls.Count;
                        if (calls.GetArrayLength() > remaining) Incomplete = true;
                        foreach (var call in calls.EnumerateArray().Take(remaining))
                        {
                            var function = Field(call, "function");
                            var name = Text(Field(function, "name"));
                            var arguments = Field(function, "arguments");
                            toolCalls.Add(new
                            {
                                messageIndex,
                                callId = Label(Text(Field(call, "id"))),
                                name = log.Options.IncludeToolArguments ? Label(name) : ResponseName(name),
                                argumentSet = ArgumentSet(argumentSets, name, arguments),
                                arguments = log.Options.IncludeToolArguments ? Capture(arguments) : null
                            });
                        }
                    }
                    if (role == "tool")
                    {
                        if (text is not null) resultSets.TryAdd(text, resultSets.Count + 1);
                        toolResults.Add(new
                        {
                            messageIndex,
                            callId = Label(toolCallId),
                            name = ResponseName(toolName),
                            resultSet = text is null ? (int?)null : resultSets[text],
                            contentLength = text?.Length
                        });
                    }
                }
                else Incomplete = true;
                if (role == "system" && log.Options.IncludeSystemPrompt) system.Add(Text(Field(message, "content")));
            }
            nativeRequest = new
            {
                model = Text(Field(body, "model")),
                stream = Field(body, "stream").ValueKind == JsonValueKind.True,
                roles,
                messageLengths,
                messages,
                format = messages is null ? null : Capture(Field(body, "format")),
                options = messages is null ? null : Capture(options),
                toolCalls,
                toolResults,
                systemPrompts = log.Options.IncludeSystemPrompt ? system : null,
                tools,
                think = think.ValueKind is JsonValueKind.False or JsonValueKind.True || Text(think) is "low" or "medium" or "high"
                    ? (JsonElement?)think.Clone() : null,
                temperature = Field(options, "temperature") is { ValueKind: JsonValueKind.Number } temperature
                    ? (JsonElement?)temperature.Clone() : null,
                num_ctx = Number(Field(options, "num_ctx")),
                num_predict = Number(Field(options, "num_predict"))
            };
        }
        catch (Exception) { Incomplete = true; }
    }

    private static int? ArgumentSet(List<(string? Name, JsonElement Arguments)> sets, string? name, JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object) return null;
        var prior = sets.FindIndex(set => set.Name == name && JsonElement.DeepEquals(set.Arguments, arguments));
        if (prior >= 0) return prior + 1;
        sets.Add((name, arguments));
        return sets.Count;
    }

    internal void ReadNativeLine(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            using var json = JsonDocument.Parse(bytes);
            var frame = json.RootElement;
            ObserveMeasurements(frame);
            if (log is null) return;
            providerError |= Field(frame, "error").ValueKind == JsonValueKind.String;
            nativeDone |= Field(frame, "done").ValueKind == JsonValueKind.True;
            nativeFinish = Text(Field(frame, "done_reason")) switch
            {
                "stop" => "stop",
                "length" => "length",
                null => nativeFinish,
                _ => "other"
            };
            inputTokens = Number(Field(frame, "prompt_eval_count")) ?? inputTokens;
            outputTokens = Number(Field(frame, "eval_count")) ?? outputTokens;
            var message = Field(frame, "message");
            hasThinking |= !string.IsNullOrEmpty(Text(Field(message, "thinking")));
            if (Text(Field(message, "content")) is { Length: > 0 } text)
            {
                hasText = true;
                const string tag = "<tool_call>";
                var fragment = tail + text;
                textToolTag |= fragment.Contains(tag, StringComparison.Ordinal);
                tail = fragment[Math.Max(0, fragment.Length - tag.Length + 1)..];
            }
            var calls = Field(message, "tool_calls");
            toolCallsField |= calls.ValueKind != JsonValueKind.Undefined;
            if (calls.ValueKind != JsonValueKind.Array) return;
            foreach (var call in calls.EnumerateArray())
            {
                nativeCalls++;
                var function = Field(call, "function");
                var arguments = Field(function, "arguments");
                var name = Text(Field(function, "name"));
                if (arguments.ValueKind != JsonValueKind.Object) nonObjectArguments++;
                if (nativeNames.Count < ListLimit) nativeNames.Add(ResponseName(name));
                if (log.Options.IncludeToolArguments) ReadNativeCall(call, function, name, arguments);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            Incomplete = true;
        }
    }

    private void ReadNativeCall(JsonElement call, JsonElement function, string? name, JsonElement arguments)
    {
        var bytes = arguments.ValueKind == JsonValueKind.Undefined ? 0 : Encoding.UTF8.GetByteCount(arguments.GetRawText());
        if (nativeCallDetails.Count >= ListLimit || bytes > RequestLimit - nativeArgumentBytes)
        {
            Incomplete = true;
            return;
        }
        nativeArgumentBytes += bytes;
        nativeCallDetails.Add(new
        {
            callId = Label(Text(Field(call, "id"))),
            index = Number(Field(function, "index")),
            name = Label(name),
            arguments = Capture(arguments)
        });
    }

    private void ObserveMeasurements(JsonElement frame)
    {
        var message = Field(frame, "message");
        var calls = Field(message, "tool_calls");
        if (firstUsefulContent is null && (Text(Field(message, "content")) is { Length: > 0 }
            || calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0))
            firstUsefulContent = Stopwatch.GetElapsedTime(startedTimestamp).Ticks * 100;
        if (Field(frame, "done").ValueKind != JsonValueKind.True) return;

        long? ReadMetric(string name) => Number(Field(frame, name)) is >= 0 and { } value ? value : null;
        var input = ReadMetric("prompt_eval_count");
        var cached = ReadMetric("prompt_eval_cached_count");
        var output = ReadMetric("eval_count");
        long? uncached = input is { } total && cached is >= 0 && cached <= total ? total - cached : null;
        NativeUsage = new(input, output, input <= long.MaxValue - output ? input + output : null)
        {
            InferenceMetrics = new(cached, uncached,
                ReadMetric("prompt_eval_duration"), ReadMetric("eval_duration"),
                ReadMetric("load_duration"), ReadMetric("total_duration"), firstUsefulContent)
        };
    }

    internal void Mapped(IEnumerable<AIContent> contents, IEnumerable<AepContent> exported, AepFinishReason? reason)
    {
        if (log is null) return;
        foreach (var call in contents.OfType<FunctionCallContent>())
        {
            mappedCalls++;
            if (mappedNames.Count < ListLimit) mappedNames.Add(ResponseName(call.Name));
        }
        foreach (var content in exported)
        {
            if (content.ToolCall is not { } call) continue;
            aepCalls++;
            if (aepIds.Count < ListLimit) aepIds.Add(Label(call.Id));
        }
        if (reason is not null)
        {
            finish = reason.ToString();
            Status = "completed";
        }
    }

    public void Dispose()
    {
        current.Value = previous;
        log?.Enqueue(new
        {
            started,
            traceId,
            inferenceId = Guid.NewGuid(),
            model,
            streaming,
            status = Status,
            incomplete = Incomplete || nativeRequest is null || !nativeDone,
            aepRequest = new { tools = offered.Select(Label).ToArray(), priorCallIds, toolResultIds = resultIds },
            nativeRequest,
            nativeResponse = new
            {
                toolCalls = nativeCalls,
                names = nativeNames.ToArray(),
                toolCallDetails = log.Options.IncludeToolArguments ? nativeCallDetails : null,
                toolCallsField,
                nonObjectArguments,
                done = nativeDone,
                doneReason = nativeFinish,
                hasText,
                hasThinking,
                textToolTag,
                providerError,
                inputTokens,
                outputTokens,
                metrics = NativeUsage?.InferenceMetrics
            },
            ollamaSharp = new { toolCalls = mappedCalls, names = mappedNames.ToArray() },
            aepResponse = new { toolCalls = aepCalls, callIds = aepIds.ToArray(), finishReason = finish }
        });
    }
}
