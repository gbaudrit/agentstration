using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class PublishedPackDependencyClosureTests : ModelManagementApiTestBase
{
    [TestMethod]
    [DataRow("control")]
    [DataRow("false-conflict")]
    [DataRow("stale-version")]
    public async Task DiscardedDraftCannotConstrainAnExplicitFlow(string scenario)
    {
        const string leaf = "a-leaf", middle = "b-middle", root = "z-root";
        const string one = "1.0.0", two = "2.0.0";
        await using var host = Factory();
        using var client = host.CreateClient();
        var author = await GetBootstrapContextAsync(host);
        var scope = ResourceScopeRef.Workspace(author.WorkspaceId);
        using var edit = host.Services.GetRequiredService<IRequestContextScopeFactory>().Push(author);
        var flows = host.Services.GetRequiredService<FlowService>();
        var spec = new WorkflowFlowDefinition("input", [new("input", FlowNodeKind.Input)], []);
        await CreateAsync(leaf, Graph("old"));
        await UpdateAsync(leaf, Graph("current"));
        await flows.PublishVersionExactAsync(scope, new FlowId(leaf), two, true, default);
        await CreateAsync(middle, scenario == "stale-version" ? Graph("independent") : Graph("published", leaf, two));
        await CreateAsync(root, Graph("root", middle, one));
        if (scenario != "control")
            await UpdateAsync(middle, Graph("discarded draft", leaf, one));

        var packs = host.Services.GetRequiredService<PackCompositionService>();
        var keys = new[] { leaf, middle, root }.Select(name => new PackCompositionResourceKey(FlowResourceKinds.Flow, name)).ToArray();
        await VerifyArchiveAsync("chain-forward", keys);
        await VerifyArchiveAsync("chain-reverse", keys.Reverse().ToArray());

        async Task VerifyArchiveAsync(string name, PackCompositionResourceKey[] selection)
        {
            var preview = await packs.PreviewAsync(new(selection), default);
            Assert.IsTrue(preview.CanCreate, string.Join(", ", preview.Issues.Select(issue => issue.Code)));
            var result = await packs.CreateProjectAsync(new() { Publisher = "tests", Name = name, Version = one, Resources = selection }, default);
            var artifact = result.Value.Definition.SourceArtifact!;
            await using var stream = await host.Services.GetRequiredService<IPackArtifactStore>().OpenReadAsync(artifact, default);
            var archive = await new ZipPackArchiveReader().ReadAsync(stream, artifact.FileName, default);
            var selectedMiddle = archive.Resources.Single(item => item.Name == middle).Manifest.GetProperty("definition");
            Assert.AreEqual(one, selectedMiddle.GetProperty("version").GetString());
            var selectedLeaf = archive.Resources.Single(item => item.Name == leaf).Manifest.GetProperty("definition");
            Assert.AreEqual(two, selectedLeaf.GetProperty("version").GetString());
            Assert.AreEqual("current", selectedLeaf.GetProperty("graph").GetProperty("steps").EnumerateArray()
                .Single(step => step.GetProperty("name").GetString() == "success")
                .GetProperty("outputMapping").GetProperty("marker").GetString());
        }

        async Task CreateAsync(string name, FlowGraphDefinition graph)
        {
            var created = await flows.CreateExactAsync(scope, new(name, null, one, true, spec, Graph: graph), default, default);
            await flows.PublishVersionExactAsync(scope, created.Value.Id, one, true, default);
        }
        async Task UpdateAsync(string name, FlowGraphDefinition graph)
        {
            var id = new FlowId(name);
            var current = (await flows.GetExactAsync(scope, id, default))!;
            await flows.UpdateExactAsync(scope, id, new(null, two, true, spec, Graph: graph), current.ETag, default);
        }
        FlowGraphDefinition Graph(string marker, string? target = null, string? version = null)
        {
            var input = new InputFlowStepDefinition { Name = "input" };
            var output = new OutputFlowStepDefinition { Name = "success", OutputMapping = JsonSerializer.SerializeToElement(new { marker }) };
            return new()
            {
                EntryStep = "input",
                Steps = target is null ? [input, output] : [input, new FlowCallStepDefinition
                { Name = "invoke", Flow = new(target, FlowCallVersionStrategy.Exact, version, ScopeRef: scope) }, output],
                Transitions = target is null ? [new("done", "input", "completed", "success")] :
                    [new("call", "input", "completed", "invoke"), new("done", "invoke", "success", "success")]
            };
        }
    }
}
