using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Flows;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

using static Agentstration.TestFixtures.FlowAuthoringGraphFixtures;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task RepositoryResolverFindsNamespacedPublishedVersionsAndIndirectCycles()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var parent = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand(
            "parent", null, "1.0.0", true, PlaceholderDefinition(), Graph: Graph()), default);
        var publishedParent = await fixture.Service.PublishVersionAsync(TestScope.WorkspaceId, parent.Value.Id, "1.0.0", true, default);
        Assert.AreEqual(parent.Value.Uid, publishedParent.Value.ResourceUid);

        var childGraph = Graph(new FlowCallStepDefinition
        {
            Name = "parent-call",
            Flow = new("parent", FlowCallVersionStrategy.Exact, "1.0.0"),
            InputMapping = JsonSerializer.SerializeToElement(new { })
        });
        var child = await fixture.Service.CreateAsync(TestScope.WorkspaceId, new CreateFlowCommand(
            "child", null, "1.0.0", true, PlaceholderDefinition(), Graph: childGraph), default);
        await fixture.Service.PublishVersionAsync(TestScope.WorkspaceId, child.Value.Id, "1.0.0", true, default);

        var resolver = new ManagementFlowResourceReferenceResolver(null!, fixture.Repository);
        var target = await resolver.ResolveFlowAsync(TestScope.WorkspaceId, ResourceNamespace.Default, new("child"), default);

        Assert.IsNotNull(target);
        Assert.AreEqual("1.0.0", target.Version);
        CollectionAssert.Contains(target.Outputs!.Select(output => output.Name).ToArray(), "output");
        Assert.IsTrue(await resolver.CreatesFlowCycleAsync(TestScope.WorkspaceId, parent.Value.Id, target, default));
        var otherWorkspace = new WorkspaceId(Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"));
        Assert.IsNull(await resolver.ResolveFlowAsync(otherWorkspace, ResourceNamespace.Default, new("child"), default));
    }

    private static RoutingFlowDefinition PlaceholderDefinition() =>
        new(FlowRoutingStrategy.Deterministic, [new(FlowTargetKind.Agent, "placeholder")]);
}
