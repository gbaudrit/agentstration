using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeWorkerOperationGateway
{
    // Observe the actual arguments before the client can mutate them. The original observation
    // contains only eligible content. Prepared context is deliberately absent in both snapshots.
    private RuntimeGovernedModelRequest ObserveClientInput(
        RuntimeGovernedModelRequest request, RuntimeModelCall call, ChatMessage[] messages)
    {
        if (request.ReplacementObservation is not { } observation || !request.AllowToolInputCapture
            || !request.Options.PersistModelInputBeforeReplacement || captures is null || captureOptions is null)
            return request with { ReplacementObservation = null };

        try
        {
            var partial = observation.Partial;
            var captureLimits = observation.CaptureLimits;
            var remaining = captureOptions.MaximumResponseLength;
            List<ModelInputComparisonPart> parts = [];
            foreach (var part in observation.Parts)
            {
                var message = messages.ElementAtOrDefault(request.PreparedContext.Count + part.MessageIndex);
                var content = message?.Contents.ElementAtOrDefault(part.ContentIndex);
                string? sent = content switch
                {
                    TextContent text when part.ToolCallId is null && request.Options.PersistModelPrompt => text.Text,
                    FunctionResultContent tool when message!.Role == ChatRole.Tool && part.ToolCallId == tool.CallId
                        && request.Options.PersistToolResponses is true => JsonSerializer.Serialize(tool.Result, ProcessJson),
                    _ => null
                };
                if (sent is null) { partial = true; continue; }

                var candidate = part with
                {
                    Role = message!.Role.Value,
                    Sent = sent,
                    ChangedAfterReplacement = part.ToolCallId is null
                        ? !string.Equals(part.Sent, sent, StringComparison.Ordinal)
                        : !JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(part.Sent),
                            JsonSerializer.Deserialize<JsonElement>(sent))
                };
                var size = JsonSerializer.Serialize(candidate, ProcessJson).Length;
                if (size > remaining)
                {
                    captureLimits = [.. captureLimits, new(ModelInputCaptureLimitKind.ComparisonLength, captureOptions.MaximumResponseLength)];
                    break;
                }
                parts.Add(candidate);
                remaining -= size;
            }
            return request with
            {
                ReplacementObservation = observation with
                {
                    ModelCallId = call.Id,
                    TurnAttemptId = call.TurnAttemptId,
                    Parts = parts,
                    Partial = partial,
                    Truncated = observation.Truncated || captureLimits.Count > 0,
                    CaptureLimits = captureLimits
                }
            };
        }
        catch (Exception exception)
        {
            logger.LogWarning("Cannot observe input for model call {ModelCallId}: {ErrorType}", call.Id, exception.GetType().Name);
            return request with { ReplacementObservation = null };
        }
    }

    private async Task<RuntimeModelCall> StoreComparisonAsync(RuntimeGovernedModelRequest request, RuntimeModelCall call,
        string runId, DateTimeOffset completedAt, CancellationToken cancellationToken)
    {
        if (request.ReplacementObservation is not { } observation || captures is null) return call;
        try
        {
            // Honor separate capture lanes, including the successful-call gate on Tool results.
            var parts = observation.Parts.Where(part => part.ToolCallId is null ? call.HasPrompt : call.HasToolInput).ToArray();
            var comparison = observation with
            {
                Interrupted = !call.Succeeded,
                Partial = observation.Partial || parts.Length != observation.Parts.Count,
                Parts = parts
            };
            var owner = request.StepName is null ? ToolExecutionOwnerKind.RuntimeRun : ToolExecutionOwnerKind.FlowRun;
            await captures.StoreComparisonAsync(owner, request.ExecutionScopeRef, runId, comparison, completedAt, cancellationToken);
            return call with { RetainedReplacementCount = parts.Sum(part => part.Changes.Count) };
        }
        catch (Exception exception)
        {
            logger.LogWarning("Comparison unavailable for model call {ModelCallId}: {ErrorType}", call.Id, exception.GetType().Name);
            return call;
        }
    }
}
