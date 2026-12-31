using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task ToolProposalIdentifiesMissingAcquisitionOnlyWhileTheExactSourceResolves()
    {
        await using var factory = Factory();
        var fixture = await PrepareAsync(factory.Services, discoverOperation: false);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var dataSources = factory.Services.GetRequiredService<DataSourceManagementService>();
        var origin = await dataSources.CreateAsync(
            Source("proposal-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "origin" })), default);
        var source = await factory.Services.GetRequiredService<ProjectionCompositionService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            Metadata = new() { Name = "proposal-issues" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Proposal issues",
                Output = new(fixture.Storage, new(Write: true)),
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new() { Name = "alias", DataSource = new(origin.Value.Name, Owner) }]
            }
        }, default);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var path = $"/api/projections/{source.Value.Name}/tool-proposal?scopeRef=%2Finstance";
        var proposal = await client.GetFromJsonAsync<KnowledgeSourceToolProposal>(path);
        Assert.IsNotNull(proposal);
        Assert.IsFalse(proposal.Ready);
        var message = $"Data Source '{origin.Value.Address}' has no successful acquisition with artifacts.";
        var detail = new KnowledgeProposalIssue("knowledge_projection_acquisition_missing",
            new(origin.Value.Name, Owner, origin.Value.Namespace), origin.Value.Uid);
        Assert.AreEqual(message, proposal.Issues.Single());
        Assert.AreEqual(detail, proposal.IssueDetails.Single());
        var contributions = proposal.Tools.Where(tool => tool.Contribution?.BindingName == "alias").ToArray();
        Assert.HasCount(3, contributions);
        foreach (var tool in contributions)
        {
            Assert.AreEqual(message, tool.Issue);
            Assert.AreEqual(detail, tool.IssueDetail);
        }
        Assert.IsTrue(proposal.Tools.Where(tool => tool.Contribution is null).All(tool => tool.IssueDetail is null));

        // A superseded dependency must not supply a link to the current resource at the old address.
        await dataSources.PutAsync(origin.Value.Namespace, origin.Value.Name, Owner,
            origin.Value.Definition with { Enabled = false }, origin.ETag, default);
        var stale = await client.GetFromJsonAsync<KnowledgeSourceToolProposal>(path);
        Assert.IsNotNull(stale);
        var staleDetail = new KnowledgeProposalIssue("knowledge_projection_data_source_stale");
        Assert.AreEqual(staleDetail, stale.IssueDetails.Single());
        foreach (var tool in contributions)
        {
            var changed = stale.Tools.Single(candidate => candidate.Route == tool.Route);
            Assert.AreEqual(staleDetail, changed.IssueDetail);
            Assert.AreEqual(tool.ContractDigest, changed.ContractDigest);
        }
    }

    [TestMethod]
    [DataRow("read", true)]
    [DataRow("read", false)]
    [DataRow("search-regex", true)]
    [DataRow("search-regex", false)]
    public async Task NativeContentRequiresAnAvailableSnapshotOrDestination(string operation, bool retained)
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var scope = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        var origin = await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(
            Source("native-access-input", fixture, JsonSerializer.SerializeToElement(new { dataset = "native-access" })), default);
        const string text = "Début 😀 Nantes\nNantes fin";
        var transform = await PublishAsync(factory.Services, "native-access-unicode", KnowledgeFlowContracts.ArtifactTransformation,
            JsonSerializer.SerializeToElement(new
            {
                artifacts = new[] { new { artifactId = "unicode-document", kind = "inline",
                disposition = "publishable", mediaType = "text/plain", contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) } }
            }));
        var management = factory.Services.GetRequiredService<ProjectionCompositionService>();
        var source = await management.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.Projection,
            Metadata = new() { Name = "native-access" },
            ScopeRef = Owner,
            Definition = new()
            {
                DisplayName = "Native access",
                Output = retained ? new(fixture.Storage, new(Write: true)) : null,
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new() { Name = "input", DataSource = new(origin.Value.Name, Owner), RefreshIfNecessary = true,
                    MaximumAge = TimeSpan.FromHours(1), TransformationFlow = new() { Name = transform.Flow.Name,
                        ScopeRef = Owner, Version = transform.Version, UseActiveVersion = false } }]
            }
        }, default);
        Assert.IsNull(source.Value.Composition!.RetrievalFlow);
        var id = new ProjectionId(source.Value.Name, ScopeRef: Owner);
        var projections = factory.Services.GetRequiredService<KnowledgeProjectionService>();
        var exposure = factory.Services.GetRequiredService<KnowledgeSourceToolExposureService>();
        var proposal = await exposure.ProposeAsync(id, default);
        Assert.IsTrue(proposal.Ready, string.Join(", ", proposal.Issues));
        var reads = proposal.Tools.Where(tool => (tool.Operation is KnowledgeSourceOperation.Read or KnowledgeSourceOperation.SearchRegex)
            && tool.Issue is null && tool.Change != "removed");
        Assert.AreEqual(retained ? 2 : 0, reads.Count());
        Assert.IsEmpty(await projections.ListAsync(id, default));
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var path = $"/api/projections/{source.Value.Name}/content/{operation}?scopeRef=%2Finstance";
        KnowledgeAccessResult? result = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var response = operation == "read"
                ? await client.PostAsJsonAsync(path, new KnowledgeReadRequest { MaxCharacters = 4000, PreparationId = result?.PreparationId })
                : await client.PostAsJsonAsync(path, new KnowledgeRegexRequest { Pattern = "Nantes", Limit = 20, PreparationId = result?.PreparationId });
            if (!retained)
            {
                Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
                using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                StringAssert.EndsWith(problem.RootElement.GetProperty("type").GetString(), "/knowledge_access_snapshot_unavailable");
                Assert.IsEmpty(await projections.ListAsync(id, default));
                return;
            }
            response.EnsureSuccessStatusCode();
            result = await response.Content.ReadFromJsonAsync<KnowledgeAccessResult>();
            Assert.IsNotNull(result);
            if (result.State != "preparing") break;
            await Task.Delay(50);
        }
        Assert.IsNotNull(result);
        var runs = await projections.ListAsync(id, default);
        var run = runs.Single();
        Assert.AreEqual(KnowledgeProjectionState.Succeeded, run.State, run.ErrorCode);
        Assert.IsNotNull(run.Manifest);
        Assert.AreEqual("ready", result.State,
            $"{operation}, retained={retained}: {run.State}, {run.Manifest.Artifacts.Count} outputs, Snapshot {run.SnapshotName ?? "(none)"}, result={result.ErrorCode}.");
        if (operation == "read") Assert.AreEqual(text, result.Chunks.Single().Content);
        else Assert.HasCount(2, result.Matches);

        var changed = await factory.Services.GetRequiredService<ProjectionManagementService>().UpdateAsync(
            new(Owner, source.Value.Namespace, ProjectionKinds.Projection, source.Value.Name),
            source.Value.Definition with { Output = null }, source.ETag, default);
        Assert.IsFalse(changed.Value.CanProduceSnapshot);
        Assert.IsNotNull(run.SnapshotName);
        using var historical = operation == "read"
            ? await client.PostAsJsonAsync(path, new KnowledgeReadRequest { SnapshotId = run.SnapshotName, MaxCharacters = 4000 })
            : await client.PostAsJsonAsync(path, new KnowledgeRegexRequest { SnapshotId = run.SnapshotName, Pattern = "Nantes", Limit = 20 });
        Assert.AreEqual(HttpStatusCode.OK, historical.StatusCode, await historical.Content.ReadAsStringAsync());
        Assert.AreEqual("ready", (await historical.Content.ReadFromJsonAsync<KnowledgeAccessResult>())?.State);
        Assert.HasCount(1, await projections.ListAsync(id, default));
    }
}
