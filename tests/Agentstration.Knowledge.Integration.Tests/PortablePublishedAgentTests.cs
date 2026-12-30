using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Api.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Agents;
using Agentstration.Infrastructure.Packs;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class PortablePublishedAgentTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task PublishedAgentFlowKeepsItsRevisionAcrossWorkspaces()
    {
        const string parentName = "a-parent";
        const string childName = "z-analysis";
        const string agentName = "dotnet-expert";
        var spec = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], []);
        await using var source = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var sourceClient = source.CreateClient();
        var author = await GetBootstrapContextAsync(source);
        var sourceScope = ResourceScopeRef.Workspace(author.WorkspaceId);
        using var edit = source.Services.GetRequiredService<IRequestContextScopeFactory>().Push(author);
        var flows = source.Services.GetRequiredService<FlowService>();
        var agents = source.Services.GetRequiredService<AgentManagementService>();
        var initial = await agents.GetAgentAsync(agentName, default);
        Assert.IsNotNull(initial);
        var child = await CreateAndPublishAsync(childName, new()
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" },
                new AgentFlowStepDefinition { Name = "analyze", Agent = new(agentName) },
                new OutputFlowStepDefinition { Name = "success", OutputMapping = JsonSerializer.SerializeToElement(new { result = "processed" }) }],
            Transitions = [new("invoke", "input", "completed", "analyze"),
                new("ok", "analyze", "success", "success"), new("recover", "analyze", "error", "success")]
        });
        var publication = await flows.GetVersionExactAsync(sourceScope, child, "1.0.0", default);
        Assert.IsNotNull(publication);
        var selectedAgent = publication.Value.Graph!.Steps.OfType<AgentFlowStepDefinition>().Single().Agent;
        Assert.AreEqual(sourceScope, selectedAgent.ScopeRef);
        Assert.AreEqual(initial.Value.Uid, selectedAgent.ResourceUid);
        Assert.IsNotNull(selectedAgent.RevisionUid);
        const string newer = "Updated after the analysis Flow was published.";
        var changed = await agents.PutAgentAsync(initial.Value with
        {
            Definition = initial.Value.Definition with { Instructions = newer }
        }, initial.ETag, false, default);
        Assert.AreEqual(initial.Value.Generation + 1, changed.Value.Generation);
        await CreateAndPublishAsync(parentName, new()
        {
            EntryStep = "input",
            Steps = [new InputFlowStepDefinition { Name = "input" },
                new FlowCallStepDefinition { Name = "run", Flow = new(childName, FlowCallVersionStrategy.Exact, "1.0.0", ScopeRef: sourceScope) },
                new OutputFlowStepDefinition { Name = "output" }],
            Transitions = [new("invoke", "input", "completed", "run"), new("ok", "run", "success", "output")]
        });
        var composer = source.Services.GetRequiredService<PackCompositionService>();
        var selected = new PackCompositionResourceKey(FlowResourceKinds.Flow, parentName);
        var preview = await composer.PreviewAsync(new([selected]), default);
        Assert.IsTrue(preview.CanCreate, string.Join("\n", preview.Issues.Select(issue => issue.Message)));
        var project = await composer.CreateProjectAsync(new()
        {
            Publisher = "tests",
            Name = "nested-flows",
            Version = "1.0.0",
            DisplayName = "Nested Flows",
            Resources = [selected]
        }, default);
        var artifact = project.Value.Definition.SourceArtifact!;
        await using var zip = await source.Services.GetRequiredService<IPackArtifactStore>().OpenReadAsync(artifact, default);
        var archive = await new ZipPackArchiveReader().ReadAsync(zip, artifact.FileName, default);
        var exported = archive.Resources.Single(item => item.Kind == AgentResourceKinds.Agent && item.Name == agentName);
        var instructions = exported.Manifest.GetProperty("definition").GetProperty("instructions").GetString();
        var sourcePin = archive.Resources.Any(doc => doc.Manifest.GetRawText().Contains(sourceScope.Value, StringComparison.Ordinal));

        await using var destination = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var destinationClient = destination.CreateClient();
        var installer = await GetBootstrapContextAsync(destination);
        var destinationScope = ResourceScopeRef.Workspace(installer.WorkspaceId);
        Assert.AreNotEqual(sourceScope, destinationScope);
        using var install = destination.Services.GetRequiredService<IRequestContextScopeFactory>().Push(installer);
        var packs = destination.Services.GetRequiredService<PackManagementService>();
        var selections = archive.Manifest.Definition.Bindings.Select(value => new PackBindingSelection(value.Name,
            new(value.TargetKind == PackBindingTargetKind.ModelProfile ? "reasoning-default" : "maf-builtin", ResourceScopeRef.Instance, ResourceNamespace.Default))).ToArray();
        var installed = await packs.InstallAsync(archive, selections, default);
        Assert.AreEqual(InstalledPackState.Installed, installed.Value.Definition.State);
        var installedFlow = await destination.Services.GetRequiredService<FlowService>().GetVersionExactAsync(
            destinationScope, new(childName, installed.Value.Definition.Namespace), "1.0.0", default);
        Assert.IsNotNull(installedFlow);
        var installedAgent = installedFlow.Value.Graph!.Steps.OfType<AgentFlowStepDefinition>().Single().Agent;
        Assert.AreEqual(destinationScope, installedAgent.ScopeRef);
        Assert.AreNotEqual(selectedAgent.ResourceUid, installedAgent.ResourceUid);
        Assert.AreNotEqual(selectedAgent.RevisionUid, installedAgent.RevisionUid);
        Assert.IsFalse(sourcePin);
        Assert.AreEqual(initial.Value.Definition.Instructions, instructions);
        async Task<FlowId> CreateAndPublishAsync(string name, FlowGraphDefinition graph)
        {
            var created = await flows.CreateExactAsync(sourceScope, new(name, null, "1.0.0", true, spec, Graph: graph), default, default);
            _ = await flows.PublishVersionExactAsync(sourceScope, created.Value.Id, "1.0.0", true, default);
            return created.Value.Id;
        }

    }
}
