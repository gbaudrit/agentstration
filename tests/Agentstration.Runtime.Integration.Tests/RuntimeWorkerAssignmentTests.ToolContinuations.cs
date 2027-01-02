using System.Text.Json;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.AspNetCore.DataProtection;

namespace Agentstration.Runtime.Tests;

public sealed partial class RuntimeWorkerAssignmentTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ContinuationSurvivesReopeningAndUsesRunRetention(bool postgres)
    {
        await using var database = await DeferredTestDatabase.CreateAsync(postgres);
        var protector = new EphemeralDataProtectionProvider();
        RuntimeGovernedToolRequest request;
        string handle;
        await using (var original = await database.OpenAsync())
        {
            await original.CreateAssignmentAsync();
            var scope = ResourceScopeRef.Workspace(Workspace.Value);
            var tool = new RuntimeExecutionToolMaterial("fixture-tool", default, "Fixture Tool", null, default, null,
                false, null, null, null)
            { Continuation = new(1, "/after", "/next") { LifetimeSeconds = 120 } };
            var agent = new RuntimeExecutionAgentMaterial("agent", "agent", Guid.NewGuid(), "agent", 1, "revision", "digest",
                "prompt-agent", "Agent", "", "", "deterministic", default, [tool]);
            request = new(agent, tool, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, Guid.NewGuid(), Workspace, Guid.NewGuid(),
                original.RunId, null, null)
            { ExecutionScopeRef = scope, ExecutionAssignmentId = original.AssignmentId };

            using var continuations = new RuntimeToolContinuations(original.ExecutionStates, original.Clock, protector);
            var page = await continuations.ShortenAsync(request, JsonSerializer.SerializeToElement(new { next = "fixture-original" }), default);
            handle = page!.Value.GetProperty("next").GetString()!;
        }

        await using var reopened = await database.OpenAsync();
        using var resumed = new RuntimeToolContinuations(reopened.ExecutionStates, reopened.Clock, protector);
        var next = request with { Arguments = JsonSerializer.SerializeToElement(new { after = handle }) };
        var result = await resumed.ResolveAsync(next, default);
        Assert.AreEqual("fixture-original", result.Arguments?.GetProperty("after").GetString());

        await reopened.ExecutionStates.DeleteExactAsync(request.ExecutionScopeRef, request.RunId, null, default);
        var unavailable = await Assert.ThrowsExactlyAsync<Agentstration.Tools.ToolDefinitionInvocationException>(
            () => resumed.ResolveAsync(next, default));
        Assert.AreEqual("tool_continuation_unavailable", unavailable.Code);
    }
}
