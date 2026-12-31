using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    internal const string ComparisonPath = "/api/execution-comparisons/query";

    internal static RuntimeRun ComparisonAgent(RequestContext caller, string id, RuntimeRunState state) => new()
    {
        Id = id,
        Name = id,
        WorkspaceId = new(caller.WorkspaceId),
        Scope = RuntimeRunScope.Workspace(caller.TenantId, new(caller.WorkspaceId), caller.PrincipalId),
        Properties = new() { Agent = new("qualified-agent", 17), Input = new() { Messages = [] }, Execution = new() },
        Status = new() { State = state, CreatedAt = Now, StartedAt = Now, CompletedAt = state.IsTerminal() ? Now.AddSeconds(1) : null }
    };

    internal static FlowRun ComparisonFlow(RequestContext caller, string id, IReadOnlyList<FlowStepRun> steps) => UsageRun(id, steps) with
    {
        WorkspaceId = new(caller.WorkspaceId),
        Scope = FlowRunScope.Workspace(caller.TenantId, new(caller.WorkspaceId), caller.PrincipalId),
        StartedAt = Now,
        CompletedAt = Now.AddMilliseconds(200)
    };

    internal sealed class ComparisonInvoker : IToolInvoker
    {
        public ValueTask<JsonElement?> InvokeAsync(ToolExecutionContext context, CancellationToken cancellationToken) =>
            context.InvocationId == "failed" ? throw new InvalidOperationException() : ValueTask.FromResult<JsonElement?>(null);
    }
}
