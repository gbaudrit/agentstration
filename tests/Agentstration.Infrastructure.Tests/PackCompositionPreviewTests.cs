using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Work;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class PackCompositionPreviewTests
{
    [TestMethod]
    public async Task PreviewClosesDependenciesAndCreatesModelBinding()
    {
        var entry = new PackCompositionResourceKey(EntryResourceKinds.Entry, "main-entry");
        var flow = new PackCompositionResourceKey(FlowResourceKinds.Flow, "main-flow");
        var agent = new PackCompositionResourceKey(AgentResourceKinds.Agent, "concierge");
        var model = new PackCompositionResourceKey(ModelResourceKinds.ModelProfile, "reasoning");
        var catalog = new Mock<IPackWorkspaceResourceCatalog>(MockBehavior.Strict);
        AddCatalogItem(entry, new PackCompositionDependency { Target = flow, Relationship = "flow" });
        AddCatalogItem(flow, new PackCompositionDependency { Target = agent, Relationship = "agent" });
        AddCatalogItem(agent, new PackCompositionDependency
        {
            Target = model,
            Relationship = "modelProfile",
            Mode = PackCompositionDependencyMode.Binding,
            BindingTargetKind = PackBindingTargetKind.ModelProfile
        });
        catalog.Setup(value => value.GetAsync(model, It.IsAny<CancellationToken>())).ReturnsAsync(
            new PackCompositionResourceSnapshot(new()
            {
                Resource = model,
                DisplayName = "Reasoning",
                Availability = PackCompositionAvailability.BindingOnly
            }, []));
        var service = new PackCompositionService(null!, null!, null!, catalog.Object, TimeProvider.System);

        var preview = await service.PreviewAsync(new([entry]), CancellationToken.None);

        Assert.IsTrue(preview.CanCreate);
        CollectionAssert.AreEquivalent(
            new[] { "Entry/main-entry", "Flow/main-flow", "Agent/concierge" },
            preview.Resources.Select(resource => $"{resource.Resource.Kind}/{resource.Resource.Name}").ToArray());
        Assert.AreEqual(1, preview.Resources.Count(resource => resource.ExplicitlySelected));
        Assert.AreEqual(1, preview.Bindings.Count);
        Assert.AreEqual("model-reasoning", preview.Bindings[0].Name);
        Assert.AreEqual(PackBindingTargetKind.ModelProfile, preview.Bindings[0].TargetKind);
        Assert.AreEqual("concierge", preview.Bindings[0].UsedBy.Single().Name);

        void AddCatalogItem(PackCompositionResourceKey resource, PackCompositionDependency dependency) =>
            catalog.Setup(value => value.GetAsync(resource, It.IsAny<CancellationToken>())).ReturnsAsync(
                new PackCompositionResourceSnapshot(new()
                {
                    Resource = resource,
                    DisplayName = resource.Name,
                    DependencyCount = 1
                }, [dependency]));
    }
}
