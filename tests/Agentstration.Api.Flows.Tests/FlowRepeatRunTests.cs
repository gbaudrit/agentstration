using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Flows;

using static Agentstration.TestFixtures.FlowAuthoringGraphFixtures;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task RepositoryResolverDetectsDependencyCyclesThroughRepeatSteps()
    {
        await using var fixture = await FlowFixture.CreateAsync();
        var parent = await CreatePublishedGraphAsync(fixture, "parent", FlowDraftTemplates.Create("empty"));
        var child = await CreatePublishedGraphAsync(fixture, "child", RepeatGraph(1, "parent"));
        var resolver = new ManagementFlowResourceReferenceResolver(null!, fixture.Repository);
        var target = await resolver.ResolveFlowAsync(TestScope.WorkspaceId, parent.Value.Id.Namespace,
            new(child.Value.Id.Value, FlowCallVersionStrategy.Exact, "1.0.0"), default);

        Assert.IsNotNull(target);
        Assert.IsTrue(await resolver.CreatesFlowCycleAsync(TestScope.WorkspaceId, parent.Value.Id, target, default));
    }
}
