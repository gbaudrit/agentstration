using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.AspNetCore.DataProtection;

namespace Agentstration.Infrastructure.Runtime;

public sealed class ToolResponseCaptures(IRuntimeExecutionStateStore runtime, IFlowRepository flows,
    IDataProtectionProvider? protection = null) : IToolExecutionEventSink
{
    private const string StateType = "tool-response";
    private const string ModelInputType = "model-tool-input";
    private const string ComparisonType = "model-input-comparison";
    private const string ModelPromptType = "model-prompt";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    public async ValueTask PublishAsync(ToolExecutionLifecycleEvent executionEvent, CancellationToken cancellationToken)
    {
        if (executionEvent is not ToolExecutionCompleted { Response: { } response } completed) return;
        var call = completed.Context;
        if (call.TransientPayloads || call.HasSensitiveArguments || call.RunId is not { } runId) return;
        var scope = call.ScopeRef ?? ResourceScopeRef.Workspace(call.WorkspaceId!.Value.Value);
        var key = Key(call.ToolCallId, call.InvocationId);
        string? proof = null;
        if (completed.QuerySource is { } source && ProofProtector(call.OwnerKind, scope, runId, key) is { } protector)
        {
            try { proof = protector.Protect(JsonSerializer.Serialize(source, WireJson)); }
            catch (CryptographicException) { /* The capture remains restricted when proof cannot be sealed. */ }
        }
        var retained = new StoredToolCapture(response) { RequiresQuerySource = completed.RequiresQuerySource, ProtectedQuerySource = proof };
        await StoreAsync(call.OwnerKind, scope, runId, StateType, key, retained, completed.Timestamp, cancellationToken);
    }

    internal Task StoreModelInputAsync(ToolExecutionOwnerKind owner, ResourceScopeRef scope, string runId, Guid modelCallId,
        StoredToolCapture capture, DateTimeOffset timestamp, CancellationToken cancellationToken) =>
        StoreAsync(owner, scope, runId, ModelInputType, ModelInputKey(modelCallId), capture, timestamp, cancellationToken);

    internal Task<StoredToolCapture?> ReadModelInputAsync(ToolGovernanceAuditQuery query, Guid modelCallId, CancellationToken cancellationToken) =>
        ReadToolCaptureAsync(query, ModelInputType, ModelInputKey(modelCallId), cancellationToken);

    internal Task StoreModelPromptAsync(ToolExecutionOwnerKind owner, ResourceScopeRef scope, string runId, Guid modelCallId,
        ToolResponseCapture capture, DateTimeOffset timestamp, CancellationToken cancellationToken) =>
        StoreAsync(owner, scope, runId, ModelPromptType, $"prompt-{modelCallId:N}", capture, timestamp, cancellationToken);

    internal Task<ToolResponseCapture?> ReadModelPromptAsync(ToolGovernanceAuditQuery query, Guid modelCallId, CancellationToken cancellationToken) =>
        ReadAsync<ToolResponseCapture>(query, ModelPromptType, $"prompt-{modelCallId:N}", cancellationToken);

    internal Task<StoredToolCapture?> ReadAsync(ToolGovernanceAuditQuery query, CancellationToken cancellationToken) =>
        ReadToolCaptureAsync(query, StateType, Key(query.ToolCallId!, query.InvocationId!), cancellationToken);

    internal RuntimeQueryCaptureSource? ReadQuerySource(ToolGovernanceAuditQuery query, StoredToolCapture capture)
    {
        if (capture.ProtectedQuerySource is not { } proof ||
            ProofProtector(query.OwnerKind, query.ScopeRef, query.RunId, Key(query.ToolCallId!, query.InvocationId!)) is not { } protector)
            return null;
        try { return JsonSerializer.Deserialize<RuntimeQueryCaptureSource>(protector.Unprotect(proof), WireJson); }
        catch (Exception exception) when (exception is CryptographicException or JsonException) { return null; }
    }

    private IDataProtector? ProofProtector(ToolExecutionOwnerKind owner, ResourceScopeRef scope, string runId, string key) =>
        protection?.CreateProtector("Agentstration.ToolResponseCapture.QuerySource.v1", owner.ToString(), scope.Value, runId, key);

    private async Task<StoredToolCapture?> ReadToolCaptureAsync(ToolGovernanceAuditQuery query, string type, string key, CancellationToken ct)
    {
        var payload = await ReadPayloadAsync(query, type, key, ct);
        if (payload is not { } data) return null;
        if (data.TryGetProperty("capture", out _)) return data.Deserialize<StoredToolCapture>(WireJson);
        return new StoredToolCapture(data.Deserialize<ToolResponseCapture>(WireJson)!) { IsLegacy = true };
    }

    internal Task StoreComparisonAsync(ToolExecutionOwnerKind owner, ResourceScopeRef scope, string runId,
        ModelInputComparison comparison, DateTimeOffset timestamp, CancellationToken cancellationToken) =>
        StoreAsync(owner, scope, runId, ComparisonType, $"comparison-{comparison.ModelCallId:N}", comparison, timestamp, cancellationToken);

    internal Task<ModelInputComparison?> ReadComparisonAsync(ToolGovernanceAuditQuery query, Guid modelCallId, CancellationToken cancellationToken) =>
        ReadAsync<ModelInputComparison>(query, ComparisonType, $"comparison-{modelCallId:N}", cancellationToken);

    private async Task StoreAsync<T>(ToolExecutionOwnerKind owner, ResourceScopeRef scope, string runId, string type, string key,
        T capture, DateTimeOffset timestamp, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToElement(capture, WireJson);
        if (owner == ToolExecutionOwnerKind.FlowRun)
            await flows.StoreToolResponseAsync(scope, runId, key, payload, timestamp, cancellationToken);
        else if (owner == ToolExecutionOwnerKind.RuntimeRun)
            await runtime.StoreAsync(new(scope, runId, type, key, payload, timestamp), cancellationToken);
    }

    private async Task<T?> ReadAsync<T>(ToolGovernanceAuditQuery query, string type, string key, CancellationToken cancellationToken) where T : class =>
        (await ReadPayloadAsync(query, type, key, cancellationToken))?.Deserialize<T>(WireJson);

    private async Task<JsonElement?> ReadPayloadAsync(ToolGovernanceAuditQuery query, string type, string key, CancellationToken cancellationToken) =>
        query.OwnerKind == ToolExecutionOwnerKind.FlowRun
            ? await flows.GetToolResponseAsync(query.ScopeRef, query.RunId, key, cancellationToken)
            : (await runtime.GetExactAsync(query.ScopeRef, query.RunId, type, key, cancellationToken))?.Payload;

    private static string ModelInputKey(Guid modelCallId) => $"model-{modelCallId:N}";

    private static string Key(string toolCallId, string invocationId) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new[] { toolCallId, invocationId })));
}

internal sealed record StoredToolCapture(ToolResponseCapture Capture)
{
    public bool RequiresQuerySource { get; init; }
    public string? ProtectedQuerySource { get; init; }
    public IReadOnlyList<ToolCaptureQuerySegment> QuerySegments { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore] public bool IsLegacy { get; init; }
}

internal sealed record ToolCaptureQuerySegment(int Start, int Length, ModelInputQueryReceipt? Receipt);
