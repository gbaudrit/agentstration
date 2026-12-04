using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ToolResponseCaptures(IRuntimeExecutionStateStore runtime, IFlowRepository flows) : IToolExecutionEventSink
{
    private const string StateType = "tool-response";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    public async ValueTask PublishAsync(ToolExecutionLifecycleEvent executionEvent, CancellationToken cancellationToken)
    {
        if (executionEvent is not ToolExecutionCompleted { Response: { } response } completed) return;
        var call = completed.Context;
        if (call.TransientPayloads || call.HasSensitiveArguments || call.RunId is not { } runId) return;
        var scope = call.ScopeRef ?? ResourceScopeRef.Workspace(call.WorkspaceId!.Value.Value);
        var key = Key(call.ToolCallId, call.InvocationId);
        var payload = JsonSerializer.SerializeToElement(response, WireJson);
        if (call.OwnerKind == ToolExecutionOwnerKind.FlowRun)
            await flows.StoreToolResponseAsync(scope, runId, key, payload, completed.Timestamp, cancellationToken);
        else if (call.OwnerKind == ToolExecutionOwnerKind.RuntimeRun)
            await runtime.StoreAsync(new(scope, runId, StateType, key, payload, completed.Timestamp), cancellationToken);
    }

    internal async Task<ToolResponseCapture?> ReadAsync(ToolGovernanceAuditQuery query, CancellationToken cancellationToken)
    {
        var key = Key(query.ToolCallId!, query.InvocationId!);
        var payload = query.OwnerKind == ToolExecutionOwnerKind.FlowRun
            ? await flows.GetToolResponseAsync(query.ScopeRef, query.RunId, key, cancellationToken)
            : (await runtime.GetExactAsync(query.ScopeRef, query.RunId, StateType, key, cancellationToken))?.Payload;
        return payload?.Deserialize<ToolResponseCapture>(WireJson);
    }

    private static string Key(string toolCallId, string invocationId) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { toolCallId, invocationId })));
}
