using Agentstration.Artifacts.Contracts;
using Agentstration.Infrastructure.Artifacts;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class ArtifactExecutionGuardTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public async Task InternalBackendToolsRejectDirectAgentInvocation()
    {
        var guard = new ArtifactStagingExecutionGuard();
        var denied = await guard.BeforeInvokeAsync(Context(ToolExecutionOwnerKind.RuntimeRun, ArtifactCapabilities.Delete));
        var allowed = await guard.BeforeInvokeAsync(Context(ToolExecutionOwnerKind.ArtifactService, ArtifactCapabilities.Delete));
        var storageFlow = await guard.BeforeInvokeAsync(Context(ToolExecutionOwnerKind.FlowRun, ArtifactStorageWriteMcpTool.Name));
        Assert.AreEqual(ToolExecutionHookDecisionKind.Deny, denied.Kind);
        Assert.AreEqual(ToolExecutionHookDecisionKind.Allow, allowed.Kind);
        Assert.AreEqual(ToolExecutionHookDecisionKind.Allow, storageFlow.Kind);
    }

    private static ToolExecutionContext Context(ToolExecutionOwnerKind owner, string externalId) => new()
    {
        OwnerKind = owner,
        ToolCallId = "call",
        InvocationId = "invocation",
        ToolId = "tool",
        ToolName = externalId,
        ExternalToolId = externalId
    };
}
