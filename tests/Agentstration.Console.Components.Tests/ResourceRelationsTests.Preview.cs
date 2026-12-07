using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.ResourceRelations;
using Bunit;
using Bunit.TestDoubles;

namespace Agentstration.Web.Tests;

public sealed partial class ResourceRelationsTests
{
    [TestMethod]
    [DataRow("Agent")]
    [DataRow("Flow")]
    [DataRow("ExtensionRegistration")]
    [DataRow("ConnectedService")]
    [DataRow("ConnectedServiceOperation")]
    [DataRow("DataSource")]
    [DataRow("DataSourceProfile")]
    [DataRow("DataSourceQuery")]
    [DataRow("FunctionKind")]
    [DataRow("KnowledgeSource")]
    [DataRow("ModelProfile")]
    [DataRow("ModelProvider")]
    [DataRow("RuntimeProfile")]
    [DataRow("Schema")]
    [DataRow("Storage")]
    [DataRow("StorageType")]
    [DataRow("Tool")]
    [DataRow("ToolDefinition")]
    [DataRow("ToolProvider")]
    [DataRow("ToolSet")]
    [DataRow("TransformationFunction")]
    [DataRow("Trigger")]
    public async Task ConsoleSelectionSuppliesTheCommonPreviewWithExactOwnerAndSeparateActor(string kind)
    {
        var actor = ResourceScopeRef.Workspace(Guid.NewGuid());
        var identity = NodeIdentity(kind);
        var root = new SystemGraphNode(SystemGraphIds.Definition(identity.ResourceUid), identity, "definition", new(3, "observed"));
        var client = new Client([root], []);
        using var context = Context(client);
        context.ComponentFactories.AddStub<ConsoleResourcePreview>();
        var page = context.Render<ConsoleResourceRelations>(p => p
            .Add(c => c.Context, actor).Add(c => c.Namespace, root.Identity.Namespace).Add(c => c.Root, root.Id));
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("section.resource-relations").GetAttribute("aria-busy")));
        Assert.IsEmpty(page.FindComponents<Stub<ConsoleResourcePreview>>());
        await page.Find(".relations-view-switch button:nth-child(2)").ClickAsync();
        await page.Find(".relations-resource-row").ClickAsync();
        var preview = page.FindComponent<Stub<ConsoleResourcePreview>>().Instance.Parameters;
        Assert.AreEqual(ScopedResourceAddress.Create(identity.OwnerScope, identity.Namespace, kind, identity.Name), preview.Get(p => p.Address));
        Assert.AreEqual(new ResourcePreviewExpectation(actor, identity.ResourceUid, 3, "observed"), preview.Get(p => p.Expectation));
        Assert.IsEmpty(page.FindAll(".relations-detail-identity"));
        Assert.HasCount(1, page.FindAll(".relations-technical"));
        Assert.HasCount(1, client.Calls);
    }

    [TestMethod]
    [DataRow("publication", "Agent")]
    [DataRow("recorded-generation", "KnowledgeSource")]
    [DataRow("publication", "Flow")]
    [DataRow("definition", "System")]
    public async Task HistoricalStatesAndUnsupportedFamiliesKeepMetadataWithoutReadingCurrentDefinitions(string state, string kind)
    {
        var identity = NodeIdentity(kind);
        var root = new SystemGraphNode(state == "definition" ? SystemGraphIds.Definition(identity.ResourceUid) : SystemGraphIds.Generation(identity.ResourceUid, 2), identity, state, new(2));
        using var context = Context(new Client([root], []));
        context.ComponentFactories.AddStub<ConsoleResourcePreview>();
        var page = context.Render<ConsoleResourceRelations>(p => p.Add(c => c.Context, ResourceScopeRef.Instance)
            .Add(c => c.Namespace, identity.Namespace).Add(c => c.Root, root.Id));
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("section.resource-relations").GetAttribute("aria-busy")));
        await page.Find(".relations-view-switch button:nth-child(2)").ClickAsync();
        await page.Find(".relations-resource-row").ClickAsync();
        Assert.AreEqual("resource", page.Find("aside h3").TextContent);
        Assert.IsEmpty(page.FindComponents<Stub<ConsoleResourcePreview>>());
        Assert.HasCount(1, page.FindAll(".relations-technical"));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task GenerationGroupsUseSavedPreviewsOnlyWhenTheCurrentDefinitionProvesTheSameGeneration(bool current)
    {
        var identity = NodeIdentity("ConnectedServiceOperation");
        var root = new SystemGraphNode(SystemGraphIds.Generation(identity.ResourceUid, 2), identity, "recorded-generation", new(2));
        var definition = new SystemGraphNode(SystemGraphIds.Definition(identity.ResourceUid), identity, "definition", new(current ? 2 : 3, "saved"));
        using var context = Context(new Client([root, definition], [new(root.Id, definition.Id, "generation-of")]));
        context.ComponentFactories.AddStub<ConsoleResourcePreview>();
        var page = context.Render<ConsoleResourceRelations>(p => p.Add(c => c.Context, ResourceScopeRef.Instance)
            .Add(c => c.Namespace, identity.Namespace).Add(c => c.Root, root.Id));
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("section.resource-relations").GetAttribute("aria-busy")));
        await page.Find(".relations-view-switch button:nth-child(2)").ClickAsync();
        await page.Find(".relations-resource-row").ClickAsync();
        Assert.AreEqual(current ? 1 : 0, page.FindComponents<Stub<ConsoleResourcePreview>>().Count);
        if (current)
            Assert.AreEqual(new ResourcePreviewExpectation(ResourceScopeRef.Instance, identity.ResourceUid, 2, "saved"),
                page.FindComponent<Stub<ConsoleResourcePreview>>().Instance.Parameters.Get(p => p.Expectation));
        else Assert.HasCount(1, page.FindAll(".relations-detail-identity"));
    }

    [TestMethod]
    public async Task GraphWithoutAHostTemplateNeedsNoFamilyPreviewOrClient()
    {
        var root = Node("agent") with { Identity = NodeIdentity("Agent") };
        root = root with { Id = SystemGraphIds.Definition(root.Identity.ResourceUid) };
        using var context = Context(new Client([root], []));
        var page = Render(context, root, ResourceScopeRef.Instance);
        page.WaitForAssertion(() => Assert.AreEqual("false", page.Find("section.resource-relations").GetAttribute("aria-busy")));
        await page.Find(".relations-view-switch button:nth-child(2)").ClickAsync();
        await page.Find(".relations-resource-row").ClickAsync();
        Assert.AreEqual("resource", page.Find("aside h3").TextContent);
        Assert.IsEmpty(page.FindComponents<ConsoleResourcePreview>());
    }

    private static SystemGraphIdentity NodeIdentity(string kind) => new(Guid.NewGuid(), ResourceScopeRef.Instance, new("shared"), kind, "resource");
}
