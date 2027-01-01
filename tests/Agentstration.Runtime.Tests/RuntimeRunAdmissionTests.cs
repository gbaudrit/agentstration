using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Moq;

namespace Agentstration.Runtime.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class RuntimeRunAdmissionTests
{
    [TestMethod]
    public void ExistingRunOptionsKeepBeforeReplacementRetentionOff()
    {
        var options = JsonSerializer.Deserialize<RuntimeExecutionOptions>("""{"PersistModelPrompt":true}""");

        Assert.IsNotNull(options);
        Assert.IsTrue(options.PersistModelPrompt);
        Assert.IsFalse(options.PersistModelInputBeforeReplacement);
        Assert.DoesNotContain(nameof(RuntimeExecutionOptions.PersistModelInputBeforeReplacement), JsonSerializer.Serialize(options));
    }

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

    [TestMethod]
    public async Task RunAdmissionPersistsTheExactRevisionAndDeployment()
    {
        var scope = RuntimeRunScope.Workspace(Guid.NewGuid(), new(Guid.NewGuid()), Guid.NewGuid());
        var deployment = new RuntimeDeploymentReference(Guid.NewGuid(), Guid.NewGuid(), scope.ScopeRef, ResourceNamespace.Default, "production");
        const string definitionHash = "admitted-revision";
        var agentId = Guid.NewGuid();
        var revisionId = Guid.NewGuid();
        var reference = new RuntimeAgentReference("test-agent", 3)
        {
            ScopeRef = ResourceScopeRef.Instance,
            ResourceUid = agentId,
            RevisionUid = revisionId,
            DefinitionHash = definitionHash,
            Deployment = deployment
        };
        var definition = new ExecutableAgentDefinition
        {
            AgentId = agentId,
            AgentKey = reference.ResourceId,
            DisplayName = "Test Agent",
            Description = "",
            AgentVersion = reference.Version,
            EffectiveInstructions = "",
            ModelProfileName = "model",
            RuntimeProfileName = "runtime",
            EffectiveToolNames = [],
            MiddlewareIds = [],
            ContextProviderIds = [],
            Capabilities = [],
            Handler = "test",
            DefinitionHash = definitionHash
        };
        var resolved = new ResolvedRuntimeAgent(definition.AgentId, definition.AgentKey, definition.AgentVersion,
            "", "revision", definition.RuntimeProfileName, definition.ModelProfileName, definition, true, "Ready", null)
        {
            AgentScopeRef = reference.ScopeRef,
            RevisionUid = revisionId,
            Deployment = deployment
        };
        var agents = new Mock<IRuntimeAgentResolver>();
        agents.Setup(x => x.ResolveAsync(reference, It.IsAny<CancellationToken>())).ReturnsAsync(resolved);
        var store = new Mock<IRuntimeRunStore>();
        store.Setup(x => x.CreateAsync(It.IsAny<RuntimeRun>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RuntimeRun run, CancellationToken _) => new StoredRuntimeRun(run, "etag", run.Status.CreatedAt));
        var runtime = new RuntimeRunService(store.Object, Mock.Of<IRuntimeRunQueue>(), Mock.Of<IRuntimeRunExecutionScope>(),
            Mock.Of<IAgentRuntimePreparationService>(), agents.Object, Mock.Of<IRuntimeAgentAccessValidator>(),
            new RuntimeRunStateManager(store.Object, TimeProvider.System), TimeProvider.System);

        var stored = await runtime.CreateAsync(scope, reference,
            new() { Messages = [new(RuntimeMessageRole.User, "test prompt")] },
            new() { PersistModelInputBeforeReplacement = true }, RuntimeRunOrigin.Console, "operator", default);

        Assert.AreEqual(reference, stored.Value.Properties.Agent);
        Assert.IsTrue(stored.Value.Properties.Execution.PersistModelInputBeforeReplacement);
        Assert.IsFalse(stored.Value.Properties.Execution.PersistModelPrompt);
        Assert.IsNull(stored.Value.Properties.Execution.PersistToolResponses);
    }
}
