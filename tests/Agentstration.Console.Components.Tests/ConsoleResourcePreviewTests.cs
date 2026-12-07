using Agentstration.Resources;
using Agentstration.Web.Components;
using Bunit;
using Bunit.TestDoubles;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ConsoleResourcePreviewTests
{
    [TestMethod]
    [DataRow("Agent")]
    [DataRow("Flow")]
    [DataRow("KnowledgeSource")]
    public void CommonPreviewPreservesOwnerNamespaceAndSeparateActorInFamilyActions(string kind)
    {
        using var context = new BunitContext();
        context.ComponentFactories.AddStub<AgentResourcePreview>();
        context.ComponentFactories.AddStub<FlowResourcePreview>();
        context.ComponentFactories.AddStub<KnowledgeSourceResourcePreview>();
        var actor = ResourceScopeRef.Workspace(Guid.NewGuid());
        var address = ScopedResourceAddress.Create(ResourceScopeRef.Instance, new("shared"), kind, "a resource");
        var expectation = new ResourcePreviewExpectation(actor, Guid.NewGuid(), 3, "saved");
        var page = context.Render<ConsoleResourcePreview>(p => p.Add(c => c.Address, address).Add(c => c.Expectation, expectation));
        string href;
        if (kind == "Agent")
        {
            var preview = page.FindComponent<Stub<AgentResourcePreview>>().Instance.Parameters;
            Assert.AreEqual(address, preview.Get(p => p.Address));
            Assert.AreEqual(expectation, preview.Get(p => p.Expectation));
            href = preview.Get(p => p.OverviewHref);
            StringAssert.Contains(href, "/namespaces/shared/agents/a%20resource?");
        }
        else if (kind == "Flow")
        {
            var preview = page.FindComponent<Stub<FlowResourcePreview>>().Instance.Parameters;
            Assert.AreEqual(address, preview.Get(p => p.Address));
            Assert.AreEqual(expectation, preview.Get(p => p.Expectation));
            href = preview.Get(p => p.DesignerHref);
            StringAssert.Contains(href, "/namespaces/shared/flows/a%20resource/designer?");
        }
        else
        {
            var preview = page.FindComponent<Stub<KnowledgeSourceResourcePreview>>().Instance.Parameters;
            Assert.AreEqual(address, preview.Get(p => p.Address));
            Assert.AreEqual(expectation, preview.Get(p => p.Expectation));
            href = preview.Get(p => p.OverviewHref);
            StringAssert.Contains(href, "/knowledge-sources/a%20resource?namespace=shared");
            StringAssert.EndsWith(preview.Get(p => p.DefinitionHref), "#definition/configuration");
        }
        StringAssert.Contains(href, "scopeRef=" + Uri.EscapeDataString(address.ScopeRef.Value));
        StringAssert.Contains(href, "context=" + Uri.EscapeDataString(actor.Value));
    }

    [TestMethod]
    public void InventoryCanKeepItsOwnAuthorizedDestinations()
    {
        using var context = new BunitContext();
        context.ComponentFactories.AddStub<FlowResourcePreview>();
        var address = ScopedResourceAddress.Create(ResourceScopeRef.Instance, ResourceNamespace.Default, "Flow", "flow");
        var page = context.Render<ConsoleResourcePreview>(p => p.Add(c => c.Address, address)
            .Add(c => c.Expectation, new ResourcePreviewExpectation(ResourceScopeRef.Instance, Guid.NewGuid()))
            .Add(c => c.OverviewHref, "/saved#overview").Add(c => c.DefinitionHref, "/saved#definition/configuration")
            .Add(c => c.DesignerHref, "/saved/designer"));
        var preview = page.FindComponent<Stub<FlowResourcePreview>>().Instance.Parameters;
        Assert.AreEqual("/saved#overview", preview.Get(p => p.OverviewHref));
        Assert.AreEqual("/saved#definition/configuration", preview.Get(p => p.DefinitionHref));
        Assert.AreEqual("/saved/designer", preview.Get(p => p.DesignerHref));
    }
}
