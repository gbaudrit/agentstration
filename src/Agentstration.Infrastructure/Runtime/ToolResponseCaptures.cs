using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ToolResponseCaptures(IRuntimeExecutionStateStore runtime, IFlowRepository flows) : IToolExecutionEventSink
{
    private const string StateType = "tool-response";
    private const string EffectiveResponseType = "model-tool-response";
    private const string ModelInputType = "model-tool-input";
    private const string ModelPromptType = "model-prompt";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    public async ValueTask PublishAsync(ToolExecutionLifecycleEvent executionEvent, CancellationToken cancellationToken)
    {
        if (executionEvent is not ToolExecutionCompleted { Response: { } response } completed) return;
        var call = completed.Context;
        if (call.TransientPayloads || call.HasSensitiveArguments || call.RunId is not { } runId) return;
        var scope = call.ScopeRef ?? ResourceScopeRef.Workspace(call.WorkspaceId!.Value.Value);
        var key = Key(call.ToolCallId, call.InvocationId);
        await StoreAsync(call.OwnerKind, scope, runId, StateType, key, response, completed.Timestamp, cancellationToken);
    }

    internal Task StoreEffectiveResponseAsync(ToolExecutionContext call, ToolResponseCapture capture, DateTimeOffset timestamp,
        CancellationToken cancellationToken) =>
        StoreAsync(call.OwnerKind, call.ScopeRef!.Value, call.RunId!, EffectiveResponseType,
            EffectiveResponseKey(call.ToolCallId, call.InvocationId), capture, timestamp, cancellationToken);

    internal Task<ToolResponseCapture?> ReadEffectiveResponseAsync(ToolGovernanceAuditQuery query, CancellationToken cancellationToken) =>
        ReadAsync(query, EffectiveResponseType, EffectiveResponseKey(query.ToolCallId!, query.InvocationId!), cancellationToken);

    internal Task StoreModelInputAsync(ToolExecutionOwnerKind owner, ResourceScopeRef scope, string runId, Guid modelCallId,
        ToolResponseCapture capture, DateTimeOffset timestamp, CancellationToken cancellationToken) =>
        StoreAsync(owner, scope, runId, ModelInputType, ModelInputKey(modelCallId), capture, timestamp, cancellationToken);

    internal Task<ToolResponseCapture?> ReadModelInputAsync(ToolGovernanceAuditQuery query, Guid modelCallId, CancellationToken cancellationToken) =>
        ReadAsync(query, ModelInputType, ModelInputKey(modelCallId), cancellationToken);

    internal Task StoreModelPromptAsync(ToolExecutionOwnerKind owner, ResourceScopeRef scope, string runId, Guid modelCallId,
        ToolResponseCapture capture, DateTimeOffset timestamp, CancellationToken cancellationToken) =>
        StoreAsync(owner, scope, runId, ModelPromptType, $"prompt-{modelCallId:N}", capture, timestamp, cancellationToken);

    internal Task<ToolResponseCapture?> ReadModelPromptAsync(ToolGovernanceAuditQuery query, Guid modelCallId, CancellationToken cancellationToken) =>
        ReadAsync(query, ModelPromptType, $"prompt-{modelCallId:N}", cancellationToken);

    internal Task<ToolResponseCapture?> ReadAsync(ToolGovernanceAuditQuery query, CancellationToken cancellationToken) =>
        ReadAsync(query, StateType, Key(query.ToolCallId!, query.InvocationId!), cancellationToken);

    private async Task StoreAsync(ToolExecutionOwnerKind owner, ResourceScopeRef scope, string runId, string type, string key,
        ToolResponseCapture capture, DateTimeOffset timestamp, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToElement(capture, WireJson);
        if (owner == ToolExecutionOwnerKind.FlowRun)
            await flows.StoreToolResponseAsync(scope, runId, key, payload, timestamp, cancellationToken);
        else if (owner == ToolExecutionOwnerKind.RuntimeRun)
            await runtime.StoreAsync(new(scope, runId, type, key, payload, timestamp), cancellationToken);
    }

    private async Task<ToolResponseCapture?> ReadAsync(ToolGovernanceAuditQuery query, string type, string key, CancellationToken cancellationToken)
    {
        var payload = query.OwnerKind == ToolExecutionOwnerKind.FlowRun
            ? await flows.GetToolResponseAsync(query.ScopeRef, query.RunId, key, cancellationToken)
            : (await runtime.GetExactAsync(query.ScopeRef, query.RunId, type, key, cancellationToken))?.Payload;
        return payload?.Deserialize<ToolResponseCapture>(WireJson);
    }

    private static string EffectiveResponseKey(string toolCallId, string invocationId) => $"effective-{Key(toolCallId, invocationId)}";

    private static string ModelInputKey(Guid modelCallId) => $"model-{modelCallId:N}";

    private static string Key(string toolCallId, string invocationId) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { toolCallId, invocationId })));
}
