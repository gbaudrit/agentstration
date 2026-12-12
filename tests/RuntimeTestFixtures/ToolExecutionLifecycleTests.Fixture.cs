using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Tests;

public sealed partial class ToolExecutionLifecycleTests
{
    private static ToolExecutionContext Context() => new()
    {
        OwnerKind = ToolExecutionOwnerKind.RuntimeRun,
        ToolCallId = "logical-call",
        InvocationId = "attempt-1",
        ToolId = "tool-resource",
        ToolName = "lookup",
        ToolProviderId = "provider-resource",
        ExternalToolId = "lookup_external",
        WorkspaceId = Workspace,
        RunId = "run-1",
        CorrelationId = "correlation-1",
        Arguments = JsonSerializer.SerializeToElement(new { secret = "argument" })
    };

    private static WorkspaceId Workspace { get; } = new(Guid.Parse("22222222-2222-2222-2222-222222222222"));

    private sealed class DelegateInvoker(
        Func<ToolExecutionContext, CancellationToken, ValueTask<JsonElement?>> invoke) : IToolInvoker
    {
        public ValueTask<JsonElement?> InvokeAsync(ToolExecutionContext context, CancellationToken cancellationToken = default) =>
            invoke(context, cancellationToken);
    }

    private sealed class DelegateHook(
        string id,
        int order,
        Func<ToolExecutionContext, CancellationToken, ValueTask<ToolExecutionHookDecision>>? before,
        Func<ToolExecutionContext, ToolExecutionOutcome, CancellationToken, ValueTask>? after) : IToolExecutionHook
    {
        public string Id { get; } = id;
        public int Order { get; } = order;

        public ValueTask<ToolExecutionHookDecision> BeforeInvokeAsync(
            ToolExecutionContext context,
            CancellationToken cancellationToken = default) =>
            before?.Invoke(context, cancellationToken) ?? ValueTask.FromResult(ToolExecutionHookDecision.Allowed);

        public ValueTask AfterInvokeAsync(
            ToolExecutionContext context,
            ToolExecutionOutcome outcome,
            CancellationToken cancellationToken = default) =>
            after?.Invoke(context, outcome, cancellationToken) ?? ValueTask.CompletedTask;
    }

    private sealed class AdvancingTimeProvider : TimeProvider
    {
        private DateTimeOffset current = new(2026, 8, 18, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            var value = current;
            current = current.AddMilliseconds(25);
            return value;
        }
    }
}
