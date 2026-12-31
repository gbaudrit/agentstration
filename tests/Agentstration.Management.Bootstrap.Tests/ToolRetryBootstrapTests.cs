using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task BootstrapPublishesIndependentRetryPoliciesForAFlowTool()
    {
        using var directory = new TemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "10-flow.yaml"), """
            apiVersion: agentstration.io/v1
            kind: Flow
            metadata:
              name: retry-tool-flow
            definition:
              version: 1.0.0
              spec:
                flowKind: workflow
                entryNodeId: input
                nodes: [{ id: input, kind: input }]
                edges: []
              graph:
                entryStep: input
                steps:
                  - { type: input, name: input }
                  - { type: output, name: output, outcome: success }
                transitions:
                  - { id: finish, fromStep: input, event: completed, toStep: output }
              publish: true
              activate: true
            """);
        await File.WriteAllTextAsync(Path.Combine(directory.Path, "20-tool.yaml"), """
            apiVersion: agentstration.io/v1
            kind: ToolDefinition
            metadata:
              name: retry-fixture
            definition:
              toolKind: flow
              displayName: Retry fixture
              version: 1.0.0
              publish: true
              flow:
                name: retry-tool-flow
              inputSchema: { type: object }
              execution:
                modelCorrection: { maximumRetries: 0 }
                technicalRetry:
                  maximumRetries: 3
                  initialDelay: '00:00:02'
                  progression: exponential
                  maximumDelay: '00:00:07'
            """);

        await using var factory = Factory(directory.Path, null);
        using var client = factory.CreateClient();
        using var health = await client.GetAsync("/health");
        health.EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        using var system = scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var service = scope.ServiceProvider.GetRequiredService<ToolDefinitionService>();
        var draft = await service.GetExactAsync("retry-fixture", ResourceNamespace.Default, ResourceScopeRef.Instance, default);
        var publication = await service.GetPublicationAsync("retry-fixture.v1.0.0", ResourceNamespace.Default, ResourceScopeRef.Instance, default);

        Assert.IsNotNull(draft);
        Assert.IsNotNull(publication);
        var expected = new RetryPolicy
        {
            MaximumRetries = 3,
            InitialDelay = TimeSpan.FromSeconds(2),
            Progression = RetryDelayProgression.Exponential,
            MaximumDelay = TimeSpan.FromSeconds(7)
        };
        Assert.AreEqual(new RetryPolicy(), draft.Value.Definition.Execution.ModelCorrection);
        Assert.AreEqual(expected, draft.Value.Definition.Execution.TechnicalRetry);
        Assert.AreEqual(draft.Value.Definition.Execution, publication.Value.Definition.Execution);
        var exported = ResourceManifestSerializer.FromYaml<ToolDefinitionResource>(
            ResourceManifestSerializer.ToYaml(draft.Value));
        Assert.AreEqual(draft.Value.Definition.Execution, exported.Definition.Execution);

        var store = scope.ServiceProvider.GetRequiredService<IResourceStore>();
        var address = ScopedResourceAddress.Create(ResourceScopeRef.Instance, ResourceNamespace.Default,
            ToolResourceKinds.Tool, "agentstration.retry-fixture.v1.0.0");
        var projection = await store.GetExactAsync<ToolResource>(address, default);
        Assert.IsNotNull(projection);
        await store.DeleteExactAsync(address, projection.ETag, default);

        var yaml = await File.ReadAllTextAsync(Path.Combine(directory.Path, "20-tool.yaml"));
        var document = ResourceManifestSerializer.FromYaml<BootstrapResourceDocument>(yaml);
        var operation = new BootstrapResourceOperationContext(Path.GetFileName(directory.Path), directory.Path, BootstrapProfileScope.Instance);
        var handler = scope.ServiceProvider.GetServices<IBootstrapResourceHandler>().Single(item => item.Kind == ToolResourceKinds.ToolDefinition);
        var changed = ResourceManifestSerializer.FromYaml<BootstrapResourceDocument>(
            yaml.Replace("displayName: Retry fixture", "displayName: Changed fixture", StringComparison.Ordinal));
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(changed, operation, default));
        Assert.IsNull(await store.GetExactAsync<ToolResource>(address, default));

        var plan = await handler.PlanAsync(document, operation, new BootstrapPlanningContext(), default);
        Assert.AreEqual(BootstrapResourceDisposition.Create, plan.Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(document, operation, default));
        var recovered = await store.GetExactAsync<ToolResource>(address, default);
        Assert.IsNotNull(recovered);
        Assert.AreEqual(expected, recovered.Value.Definition.Execution.TechnicalRetry);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(document, operation, default));

        async Task AssertConflictAsync()
        {
            var conflict = await handler.PlanAsync(document, operation, new BootstrapPlanningContext(), default);
            Assert.AreEqual(BootstrapResourceDisposition.Conflict, conflict.Disposition);
            Assert.AreEqual(BootstrapResourceApplyResult.Conflict, await handler.ApplyAsync(document, operation, default));
        }

        var metadata = new Dictionary<string, System.Text.Json.JsonElement>(recovered.Value.Definition.Metadata)
        {
            ["agentstration.toolPublicationUid"] = System.Text.Json.JsonSerializer.SerializeToElement(Guid.NewGuid())
        };
        var foreign = await store.PutExactAsync(ResourceScopeRef.Instance, recovered.Value with
        {
            Definition = recovered.Value.Definition with { Metadata = metadata }
        }, recovered.ETag, false, default);
        await AssertConflictAsync();
        await store.PutExactAsync(ResourceScopeRef.Instance, recovered.Value, foreign.ETag, false, default);

        await service.DeleteAsync(ResourceScopeRef.Instance, draft.Value.Name, draft.Value.Namespace, draft.ETag, default);
        await AssertConflictAsync();
        Assert.IsNull(await service.GetExactAsync(draft.Value.Name, draft.Value.Namespace, ResourceScopeRef.Instance, default));
        await store.PutExactAsync(ResourceScopeRef.Instance, draft.Value with { Uid = Guid.Empty, Governance = ResourceGovernance.User }, null, true, default);
        await AssertConflictAsync();
    }
}
