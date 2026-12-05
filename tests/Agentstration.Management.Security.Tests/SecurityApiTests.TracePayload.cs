using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Agentstration.Identity;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task RuntimeHistoryStreamAndRunResponsesProtectRetainedToolArguments()
    {
        await using var factory = Factory("Local");
        using var owner = UnredirectedClient(factory);
        await BootstrapAsync(owner, "runtime-trace-owner");
        var context = await owner.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(context);
        var workspace = new WorkspaceId(context.Context.WorkspaceId);
        using var reader = UnredirectedClient(factory);
        reader.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await IssueReadTokenAsync(owner, workspace.Value));

        const string privateArguments = "runtime-retained-arguments-fixture";
        const string id = "trace-payload-run";
        var tool = new RuntimeToolCall
        {
            Id = "lookup",
            InvocationId = "lookup-1",
            ToolId = "lookup",
            Name = "Lookup",
            State = RuntimeRunState.Succeeded,
            Arguments = privateArguments
        };
        var store = factory.Services.GetRequiredService<IRuntimeRunStore>();
        await store.CreateAsync(new RuntimeRun
        {
            WorkspaceId = workspace,
            Scope = RuntimeRunScope.Workspace(context.Context.TenantId, workspace, context.Context.PrincipalId),
            Id = id,
            Name = id,
            Properties = new RuntimeRunProperties
            {
                Agent = new RuntimeAgentReference("agent", 1),
                Input = new RuntimeRunInput { Messages = [new RuntimeRunMessage(RuntimeMessageRole.User, "Fixture")] },
                Execution = new RuntimeExecutionOptions()
            },
            Status = new RuntimeRunStatus { State = RuntimeRunState.Succeeded, ToolCalls = [tool], CreatedAt = DateTimeOffset.UnixEpoch }
        }, default);
        await store.AppendEventAsync(new RuntimeRunEvent
        {
            ScopeRef = ResourceScopeRef.Workspace(workspace.Value),
            EventId = Guid.NewGuid(),
            RunId = id,
            Kind = RuntimeRunEventKind.ToolCallGovernanceEvaluated,
            Timestamp = DateTimeOffset.UtcNow,
            ToolCall = tool
        }, default);

        var route = $"/api/runtime/runs/{id}";
        foreach (var endpoint in new[] { route, route + "/eventHistory", route + "/events", "/api/runtime/runs" })
        {
            using var response = await reader.GetAsync(endpoint);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var document = await response.Content.ReadAsStringAsync();
            Assert.Contains("lookup", document, StringComparison.Ordinal);
            Assert.DoesNotContain(privateArguments, document, StringComparison.Ordinal);
        }
        Assert.Contains(privateArguments, await owner.GetStringAsync(route + "/eventHistory"), StringComparison.Ordinal);
    }
}
