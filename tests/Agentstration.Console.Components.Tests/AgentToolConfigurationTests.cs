using System.Text.Json;
using Agentstration.Runtime.Abstractions;
using Agentstration.Agents;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class AgentToolConfigurationTests
{
    [TestMethod]
    public void BindingUsesOnlyOutputStringLeavesAndKeepsOtherToolsIntact()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var schema = JsonSerializer.Deserialize<JsonElement>("""
            {"type":"object","properties":{"id":{"type":"string","x-agentstration.presentation":"reference"},
                "count":{"type":"integer"}}}
            """);
        IReadOnlyList<RuntimeToolFieldPresentation> assigned = [new("other", "/id", "reference")];
        var rendered = context.Render<AgentToolPresentations>(parameters => parameters
            .Add(component => component.ToolId, "lookup")
            .Add(component => component.Schema, schema)
            .Add(component => component.Value, assigned)
            .Add(component => component.ValueChanged, values => assigned = values));
        var select = rendered.FindAll("[data-testid='field-presentation']").Single();
        select.Change("value");
        Assert.HasCount(2, assigned);
        Assert.AreEqual(new RuntimeToolFieldPresentation("lookup", "/id", "value"), assigned[1]);
        var readOnly = context.Render<AgentToolPresentations>(parameters => parameters
            .Add(component => component.ToolId, "lookup").Add(component => component.Schema, schema)
            .Add(component => component.Value, assigned).Add(component => component.ReadOnly, true));
        Assert.IsEmpty(readOnly.FindAll("select"));
    }

    [TestMethod]
    public async Task UnifiedToolCatalogUpdatesTheAssignedToolFieldPresentation()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        using var http = new HttpClient();
        context.Services.AddSingleton(new KnowledgeDefinitionsApiClient(http));
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var tool = Tool("lookup", "Lookup", "local", scopeRef: ResourceScopeRef.Instance);
        tool = tool with
        {
            Definition = tool.Definition with
            {
                Schema = new ToolSchema
                {
                    Input = JsonSerializer.Deserialize<JsonElement>("""{"type":"object"}"""),
                    Output = JsonSerializer.Deserialize<JsonElement>("""{"type":"object","properties":{"id":{"type":"string"}}}""")
                }
            }
        };
        var draft = new AgentEditorModel { Tools = [new(tool.Name, tool.ScopeRef, tool.Namespace)] };
        var page = context.Render<AgentBoundTools>(p => p.Add(c => c.Model, draft).Add(c => c.Scope, ResourceScopeRef.Instance)
            .Add(c => c.Tools, [tool]).Add(c => c.PresentationsChanged, values => draft.ToolPresentations = values));

        await page.Find("#agent-tools-individual").ClickAsync(new());
        await page.Find("[data-testid=field-presentation]").ChangeAsync("reference");

        Assert.AreEqual(new RuntimeToolFieldPresentation(ToolResourceIdentity.CatalogId(tool.Namespace, tool.Name), "/id", "reference"),
            draft.ToolPresentations.Single());
    }

    [TestMethod]
    public void ScopedProviderAndToolNamesRenderWithoutCatalogCollision()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var workspaceScope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var instanceProvider = Provider("paired", "Instance extension", ResourceScopeRef.Instance);
        var workspaceProvider = Provider("paired", "Workspace extension", workspaceScope);
        var instanceTool = Tool("content.read", "Instance read", "paired", scopeRef: ResourceScopeRef.Instance);
        var workspaceTool = Tool("content.read", "Workspace read", "paired", scopeRef: workspaceScope);

        var rendered = context.Render<AgentToolConfiguration>(parameters => parameters
            .Add(component => component.Providers, [instanceProvider, workspaceProvider])
            .Add(component => component.Tools, [instanceTool, workspaceTool])
            .Add(component => component.Categories,
            [
                Category("content", "Content", ["content.read"], ResourceScopeRef.Instance),
                Category("content", "Content", ["content.read"], workspaceScope)
            ]));

        Assert.AreEqual(2, rendered.FindAll(".agent-tool-group").Count);
        Assert.AreEqual(2, rendered.FindAll(".agent-tool-option").Count);
        Assert.AreEqual(2, rendered.FindAll(".agent-tool-name").Select(link => link.GetAttribute("href")).Distinct(StringComparer.Ordinal).Count());
        StringAssert.Contains(rendered.Markup, Uri.EscapeDataString(ResourceScopeRef.Instance.Value));
        StringAssert.Contains(rendered.Markup, Uri.EscapeDataString(workspaceScope.Value));
    }

    [TestMethod]
    public void UncategorizedToolsKeepCatalogAndProviderNavigation()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");

        var rendered = context.Render<AgentToolConfiguration>(parameters => parameters
            .Add(component => component.Providers, [Provider("notifications", "Notifications MCP"), Provider("workspace", "Workspace MCP")])
            .Add(component => component.Tools,
            [
                Tool("notifications.send", "Send notification", "notifications", "Creates an in-product notification for a workspace member."),
                Tool("workspace.list", "List workspaces", "workspace"),
                Tool("notifications.history", "Notification history", "notifications")
            ]));

        Assert.AreEqual("/tools", rendered.Find("[data-testid='manage-mcp-tools']").GetAttribute("href"));
        Assert.AreEqual(1, rendered.FindAll(".agent-tool-group").Count);
        Assert.AreEqual(2, rendered.FindAll("[data-provider='notifications']").Count);
        Assert.AreEqual(
            "/tools/providers/notifications",
            rendered.Find("[data-provider='notifications'] .provider a").GetAttribute("href"));
        StringAssert.Contains(rendered.Find("[data-provider='workspace']").TextContent, "Workspace MCP");
        Assert.AreEqual(
            "Creates an in-product notification for a workspace member.",
            rendered.Find("[role='tooltip']").TextContent.Trim());
        Assert.AreEqual(
            "/tools/notifications.send",
            rendered.FindAll(".agent-tool-name").Single(link => link.TextContent.Trim() == "Send notification").GetAttribute("href"));
    }

    [TestMethod]
    public async Task SelectionReturnsTheCompleteAgentToolSet()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        IReadOnlyList<ResourceReference>? selected = null;

        var rendered = context.Render<AgentToolConfiguration>(parameters => parameters
            .Add(component => component.Providers, [Provider("notifications", "Notifications MCP")])
            .Add(component => component.Tools,
            [
                Tool("notifications.send", "Send notification", "notifications"),
                Tool("notifications.history", "Notification history", "notifications")
            ])
            .Add(component => component.Direct, [new ResourceReference("notifications.send")])
            .Add(component => component.DirectChanged, values => selected = values));

        await rendered.FindAll("input[type='checkbox']").Single(input => !input.HasAttribute("checked")).ChangeAsync(true);

        CollectionAssert.AreEqual(
            new[] { "notifications.send", "notifications.history" },
            selected?.Select(r => r.Name).ToArray());
    }

    [TestMethod]
    public async Task CategoryRepresentsPartialSelectionAndFlattensBulkActionToToolIds()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        IReadOnlyList<ResourceReference>? selected = null;
        var tools = new[]
        {
            Tool("notifications.send", "Send notification", "notifications"),
            Tool("workspace.list", "List workspaces", "workspace")
        };
        var category = Category("base-tools", "Base tools", tools.Select(tool => tool.Name).ToArray());

        var rendered = context.Render<AgentToolConfiguration>(parameters => parameters
            .Add(component => component.Providers, [Provider("notifications", "Notifications MCP"), Provider("workspace", "Workspace MCP")])
            .Add(component => component.Tools, tools)
            .Add(component => component.Categories, [category])
            .Add(component => component.Direct, [new ResourceReference("notifications.send")])
            .Add(component => component.DirectChanged, values => selected = values));

        var selector = rendered.Find("[data-category='base-tools']");
        Assert.AreEqual("mixed", selector.GetAttribute("aria-checked"));
        await selector.ClickAsync(new());
        CollectionAssert.AreEquivalent(new[] { "notifications.send", "workspace.list" }, selected?.Select(r => r.Name).ToArray());

        var selectedRendered = context.Render<AgentToolConfiguration>(parameters => parameters
            .Add(component => component.Providers, [Provider("notifications", "Notifications MCP"), Provider("workspace", "Workspace MCP")])
            .Add(component => component.Tools, tools)
            .Add(component => component.Categories, [category])
            .Add(component => component.Direct, selected!)
            .Add(component => component.DirectChanged, values => selected = values));
        await selectedRendered.Find("[data-category='base-tools']").ClickAsync(new());
        Assert.HasCount(0, selected!);
    }

    [TestMethod]
    public void ToolSetGrantedToolIsCheckedReadOnlyAndKeepsItsProvenance()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");

        var rendered = context.Render<AgentToolConfiguration>(parameters => parameters
            .Add(component => component.Providers, [Provider("documentation", "Documentation")])
            .Add(component => component.Tools,
            [
                Tool("documentation.search", "Documentation search", "documentation", scopeRef: ResourceScopeRef.Instance),
                Tool("documentation.read", "Documentation read", "documentation")
            ])
            .Add(component => component.Direct, [new ResourceReference("documentation.read")])
            .Add(component => component.Versions, [AgentToolSetConfigurationTests.Version("agentstration-documentation", "1.0.0")])
            .Add(component => component.Selected, [SearchSelection()]));

        var inherited = rendered.Find("input[aria-label='Documentation search']");
        Assert.IsTrue(inherited.HasAttribute("checked"));
        Assert.IsTrue(inherited.HasAttribute("disabled"));
        StringAssert.Contains(rendered.FindAll(".origins").Single(item => item.QuerySelector(".inherited") is not null).TextContent, "agentstration-documentation · 1.0.0");
        StringAssert.Contains(rendered.Find("[data-testid='agent-tool-access-summary']").TextContent, "2");
    }

    [TestMethod]
    public async Task CategoryBulkActionDoesNotPersistToolSetGrantedToolsAsIndividualReferences()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        IReadOnlyList<ResourceReference>? selected = null;
        var tools = new[]
        {
            Tool("documentation.search", "Documentation search", "documentation", scopeRef: ResourceScopeRef.Instance),
            Tool("documentation.read", "Documentation read", "documentation")
        };

        var rendered = context.Render<AgentToolConfiguration>(parameters => parameters
            .Add(component => component.Providers, [Provider("documentation", "Documentation")])
            .Add(component => component.Tools, tools)
            .Add(component => component.Categories, [Category("knowledge", "Knowledge", tools.Select(tool => tool.Name).ToArray())])
            .Add(component => component.Versions, [AgentToolSetConfigurationTests.Version("agentstration-documentation", "1.0.0")])
            .Add(component => component.Selected, [SearchSelection()])
            .Add(component => component.DirectChanged, values => selected = values));

        Assert.AreEqual("mixed", rendered.Find("[data-category='knowledge']").GetAttribute("aria-checked"));
        await rendered.Find("[data-category='knowledge']").ClickAsync(new());

        CollectionAssert.AreEqual(new[] { "documentation.read" }, selected?.Select(r => r.Name).ToArray());
    }

    [TestMethod]
    [DataRow("en-US", "Accessible tools")]
    [DataRow("fr-FR", "Outils accessibles")]
    public async Task TabsShareDraftAndRemovingASetRetainsTheDirectGrant(string cultureName, string title)
    {
        using var culture = new TestCultureScope(cultureName);
        using var context = new BunitContext().WithCollectionPresentation();
        using var http = new HttpClient();
        context.Services.AddSingleton(new KnowledgeDefinitionsApiClient(http));
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var version = AgentToolSetConfigurationTests.Version("agentstration-documentation", "1.0.0");
        var tools = version.Members.Select(m => Tool(m.ToolName, m.Capability, "documentation", scopeRef: m.ToolScopeRef)
            with
        { Uid = m.ToolUid }).ToArray();
        var model = new AgentEditorModel { Tools = [new ResourceReference(tools[0].Name, ResourceScopeRef.Instance)] };
        var cut = context.Render<AgentBoundTools>(p => p.Add(c => c.Model, model).Add(c => c.Scope, ResourceScopeRef.Instance)
            .Add(c => c.Tools, tools).Add(c => c.Versions, [version])
            .Add(c => c.ToolSetsChanged, values => model.ToolSets = values));
        StringAssert.Contains(cut.Find("[role=tab][aria-selected=true]").TextContent, title);
        Assert.HasCount(1, cut.FindAll(".access-name"));
        await cut.Find("#agent-tools-sets").ClickAsync(new());
        await cut.Find("[role=switch]").ChangeAsync(true);
        cut.Render();
        await cut.Find("#agent-tools-access").ClickAsync(new());
        Assert.HasCount(2, cut.FindAll(".access-name"));
        Assert.HasCount(2, cut.FindAll(".origins .inherited"));
        Assert.HasCount(1, cut.FindAll(".origins .direct"));
        await cut.Find("#agent-tools-individual").ClickAsync(new());
        Assert.HasCount(2, cut.FindAll("input[checked][disabled]"));
        await cut.Find(".origins button").ClickAsync(new());
        await cut.Find("[role=switch]").ChangeAsync(false);
        cut.Render();
        await cut.Find("#agent-tools-individual").ClickAsync(new());
        Assert.IsFalse(cut.Find("input[checked]").HasAttribute("disabled"));
        Assert.AreEqual(tools[0].Name, model.Tools.Single().Name);
        Assert.IsEmpty(model.ToolSets);
    }

    [TestMethod]
    public async Task FilteredCategoryOnlyChangesVisibleAssignableToolsAndKeepsTheirScope()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        IReadOnlyList<ResourceReference>? selected = null;
        var scope = ResourceScopeRef.Instance;
        var tools = new[] { Tool("first", "First tool", "local", scopeRef: scope), Tool("second", "Second tool", "local", scopeRef: scope) };
        var cut = context.Render<AgentToolConfiguration>(p => p.Add(c => c.Tools, tools)
            .Add(c => c.Categories, [Category("local", "Local", ["first", "second"], scope)])
            .Add(c => c.DirectChanged, values => selected = values));
        await cut.Find("input[type=search]").InputAsync(new() { Value = "first" });
        await cut.Find("[data-category=local]").ClickAsync(new());
        Assert.AreEqual(new ResourceReference("first", scope, ResourceNamespace.Default), selected!.Single());
    }

    [TestMethod]
    public void ReadOnlyCatalogLocksCategoryAndIndividualSelection()
    {
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var cut = context.Render<AgentToolConfiguration>(p => p.Add(c => c.ReadOnly, true)
            .Add(c => c.Tools, [Tool("read", "Read", "local")])
            .Add(c => c.Categories, [Category("local", "Local", ["read"])]));
        Assert.IsTrue(cut.Find("[data-category=local]").HasAttribute("disabled"));
        Assert.IsTrue(cut.Find("input[type=checkbox]").HasAttribute("disabled"));
    }

    private static AgentToolSetSelection SearchSelection() => new()
    {
        ToolSet = new ResourceReference("agentstration-documentation"),
        Version = "1.0.0",
        Members = ["documentation.search"]
    };

    private static ToolProviderResource Provider(string name, string displayName, ResourceScopeRef? scopeRef = null) => new()
    {
        Uid = Guid.NewGuid(),
        ApiVersion = "agentstration.io/v1",
        Kind = ToolResourceKinds.ToolProvider,
        Metadata = new ResourceMetadata { Name = name },
        ScopeRef = scopeRef,
        Definition = new ToolProviderProperties
        {
            DisplayName = displayName,
            ProviderType = ToolProviderType.Mcp,
            Mcp = new McpToolProviderConfiguration()
        }
    };

    private static ToolResource Tool(string name, string displayName, string provider, string? description = null, ResourceScopeRef? scopeRef = null) => new()
    {
        Uid = Guid.NewGuid(),
        ApiVersion = "agentstration.io/v1",
        Kind = ToolResourceKinds.Tool,
        Metadata = new ResourceMetadata { Name = name },
        ScopeRef = scopeRef,
        Definition = new ToolResourceProperties
        {
            DisplayName = displayName,
            Description = description,
            Provider = new ResourceReference(provider, scopeRef),
            Enabled = true,
            Discovery = new ToolDiscoveryState
            {
                Available = true,
                FirstSeenAt = DateTimeOffset.UnixEpoch,
                LastSeenAt = DateTimeOffset.UnixEpoch
            }
        }
    };

    private static ToolCategoryResource Category(string name, string displayName, IReadOnlyList<string> tools, ResourceScopeRef? scopeRef = null) => new()
    {
        Uid = Guid.NewGuid(),
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolCategory,
        Metadata = new ResourceMetadata { Name = name },
        ScopeRef = scopeRef,
        Definition = new ToolCategoryProperties
        {
            DisplayName = displayName,
            Tools = tools.Select(tool => new ResourceReference(tool, scopeRef)).ToArray()
        }
    };
}
