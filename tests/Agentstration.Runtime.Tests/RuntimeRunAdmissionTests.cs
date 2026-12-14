using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Moq;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class RuntimeRunAdmissionTests
{
    [TestMethod]
    public async Task UnsupportedRuntimeParameterIsRejectedBeforeRunCreation()
    {
        var store = new Mock<IRuntimeRunStore>(MockBehavior.Loose);
        var queue = new Mock<IRuntimeRunQueue>(MockBehavior.Loose);
        var state = new RuntimeRunStateManager(store.Object, TimeProvider.System);
        var runtime = new RuntimeRunService(store.Object, queue.Object, executionScopes: null!, preparation: null!,
            agents: null!, agentAccess: null!, state, TimeProvider.System);
        var scope = new RuntimeRunScope(
            Guid.Parse("11111111-1111-1111-1111-111111111111"),
            new(Guid.Parse("22222222-2222-2222-2222-222222222222")),
            Guid.Parse("33333333-3333-3333-3333-333333333333"));
        var agent = new RuntimeAgentReference("test-agent", 3);
        var input = new RuntimeRunInput { Messages = [new(RuntimeMessageRole.User, "test prompt")] };
        var options = new RuntimeExecutionOptions
        {
            Parameters = new Dictionary<string, JsonElement> { ["model"] = JsonSerializer.SerializeToElement("other-model") }
        };

        var error = await Assert.ThrowsExactlyAsync<RuntimeRunValidationException>(() =>
            runtime.CreateAsync(scope, agent, input, options, RuntimeRunOrigin.Console, "operator", default));

        Assert.AreEqual("runtime_parameter_unsupported", error.Code);
        store.Verify(s => s.CreateAsync(It.IsAny<RuntimeRun>(), It.IsAny<CancellationToken>()), Times.Never());
        queue.Verify(q => q.EnqueueAsync(It.IsAny<RuntimeRunQueueItem>(), It.IsAny<CancellationToken>()), Times.Never());
    }
}
