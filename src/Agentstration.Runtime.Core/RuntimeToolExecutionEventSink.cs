using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public sealed class RuntimeToolExecutionEventSink(RuntimeRunStateManager runs) : IToolExecutionEventSink
{
    public async ValueTask PublishAsync(
        ToolExecutionLifecycleEvent executionEvent,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(executionEvent);
        var context = executionEvent.Context;
        if (context.OwnerKind != ToolExecutionOwnerKind.RuntimeRun)
            return;
        var scope = context.ScopeRef ?? (context.WorkspaceId is { } workspaceId
            ? Agentstration.Resources.ResourceScopeRef.Workspace(workspaceId.Value)
            : (Agentstration.Resources.ResourceScopeRef?)null);
        if (scope is null || string.IsNullOrWhiteSpace(context.RunId))
            throw new InvalidOperationException("A Runtime Run tool execution requires its Workspace and Run identities.");
        await runs.ProjectToolCallAsync(scope.Value, context.RunId, executionEvent, cancellationToken);
    }
}
