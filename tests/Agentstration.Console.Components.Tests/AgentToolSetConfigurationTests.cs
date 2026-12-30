using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Web.Components.Pages;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class AgentToolSetConfigurationTests
{
    [TestMethod]
    public async Task FullAssignmentPinsThePublishedVersion()
    {
        using var context = CreateContext();
        IReadOnlyList<AgentToolSetSelection>? selected = null;
        var rendered = context.Render<AgentToolSetConfiguration>(parameters => parameters
            .Add(component => component.Versions, [Version("documentation", "1.2.0")])
            .Add(component => component.SelectedChanged, value => selected = value));

        Assert.AreEqual("documentation", rendered.Find("[role=heading][aria-level='3'] a").TextContent);

        await rendered.Find("input[type='checkbox']").ChangeAsync(true);

        Assert.HasCount(1, selected!);
        Assert.AreEqual("documentation", selected![0].ToolSet.Name);
        Assert.AreEqual("1.2.0", selected[0].Version);
        Assert.HasCount(0, selected[0].Members);
        StringAssert.Contains(rendered.Markup, "/tools/sets/documentation");
    }

    [TestMethod]
    public async Task MemberSelectionCreatesAnExplicitSubset()
    {
        using var context = CreateContext();
        IReadOnlyList<AgentToolSetSelection>? selected = null;
        var version = Version("documentation", "1.2.0");
        var rendered = context.Render<AgentToolSetConfiguration>(parameters => parameters
            .Add(component => component.Versions, [version])
            .Add(component => component.Selected,
            [
                new AgentToolSetSelection
                {
                    ToolSet = new ResourceReference("documentation"),
                    Version = "1.2.0"
                }
            ])
            .Add(component => component.SelectedChanged, value => selected = value));

        var memberInputs = rendered.FindAll("input[type='checkbox']").Skip(1).ToArray();
        await memberInputs[0].ChangeAsync(false);

        Assert.HasCount(1, selected!);
        CollectionAssert.AreEqual(new[] { "documentation.read" }, selected![0].Members.ToArray());
    }

    [TestMethod]
    public async Task SelectingANewVersionReplacesThePreviousVersion()
    {
        using var context = CreateContext();
        IReadOnlyList<AgentToolSetSelection>? selected = null;
        var rendered = context.Render<AgentToolSetConfiguration>(parameters => parameters
            .Add(component => component.Versions, [Version("documentation", "1.0.0"), Version("documentation", "2.0.0")])
            .Add(component => component.Selected,
            [
                new AgentToolSetSelection
                {
                    ToolSet = new ResourceReference("documentation"),
                    Version = "1.0.0"
                }
            ])
            .Add(component => component.SelectedChanged, value => selected = value));

        var versionTwo = rendered.Find("[data-version='2.0.0'] input[type='checkbox']");
        await versionTwo.ChangeAsync(true);

        Assert.HasCount(1, selected!);
        Assert.AreEqual("2.0.0", selected![0].Version);
    }

    [TestMethod]
    public async Task MemberSelectionPreservesCatalogNamespaceAndClearingLastMemberRevokesGrant()
    {
        using var context = CreateContext();
        var version = Version("documentation", "1.2.0");
        version = version with { Members = version.Members.Select(m => m with { ToolNamespace = ResourceNamespace.Parse("library") }).ToArray() };
        IReadOnlyList<AgentToolSetSelection> selected = [new() { ToolSet = new ResourceReference("documentation"), Version = "1.2.0" }];
        var cut = context.Render<AgentToolSetConfiguration>(p => p.Add(c => c.Versions, [version])
            .Add(c => c.Selected, selected).Add(c => c.SelectedChanged, values => selected = values));
        await cut.FindAll(".member input")[0].ChangeAsync(false);
        Assert.AreEqual("library/documentation.read", selected.Single().Members.Single());
        cut.Render(p => p.Add(c => c.Selected, selected));
        Assert.AreEqual("mixed", cut.Find(".bulk").GetAttribute("aria-checked"));
        await cut.FindAll(".member input")[1].ChangeAsync(false);
        Assert.IsEmpty(selected);
    }

    private static BunitContext CreateContext()
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        return context;
    }

    internal static ToolSetVersionResource Version(string name, string version) => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolSetVersion,
        Metadata = new ResourceMetadata { Name = $"{name}-{version}" },
        Uid = Guid.NewGuid(),
        ToolSetUid = Guid.NewGuid(),
        ToolSetName = name,
        ToolSetGeneration = 1,
        Version = version,
        DefinitionHash = "sha256:test",
        PublishedAt = DateTimeOffset.UnixEpoch,
        Members =
        [
            Member("documentation.search", "search"),
            Member("documentation.read", "read")
        ]
    };

    private static PublishedToolSetMember Member(string name, string capability) => new()
    {
        Capability = capability,
        Route = capability,
        ToolName = name,
        ToolNamespace = ResourceNamespace.Default,
        ToolScopeRef = ResourceScopeRef.Instance,
        ToolUid = Guid.NewGuid(),
        ToolGeneration = 1,
        ProviderName = "documentation-provider",
        ProviderNamespace = ResourceNamespace.Default,
        ProviderScopeRef = ResourceScopeRef.Instance,
        ProviderUid = Guid.NewGuid(),
        ProviderGeneration = 1,
        ExternalToolId = capability,
        InputSchema = JsonSerializer.SerializeToElement(new { type = "object" })
    };
}
