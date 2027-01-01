using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceApiTests
{
    [TestMethod]
    public async Task ProjectionReadinessCodesFollowProfileActivation()
    {
        await using var factory = Factory();
        var context = await GetBootstrapContextAsync(factory);
        var scopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        var profiles = factory.Services.GetRequiredService<DataSourceProfileService>();
        var sources = factory.Services.GetRequiredService<DataSourceManagementService>();
        var projections = factory.Services.GetRequiredService<ProjectionCompositionService>();
        var workspace = ResourceScopeRef.Workspace(context.WorkspaceId);
        var ns = ResourceNamespace.Default;
        const string profile = "versioned";
        const string source = "origin";
        const string projection = "pinned-profile";
        using (scopes.PushSystem())
        {
            await CreatePublishedAcquisitionFlowAsync(factory.Services, context, "data-source-http-acquisition");
            _ = await profiles.CreateAsync(ProfileResource(profile, workspace, Profile()), default);
            _ = await profiles.PublishAsync(ns, profile, workspace, new("1.0.0"), default);
            _ = await sources.CreateAsync(SourceResource(source, workspace, new(profile, workspace)), default);
        }

        // Two required aliases produce the same diagnostic. The optional alias has a row only.
        using (scopes.Push(context))
        {
            _ = await projections.CreateAsync(new ProjectionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = KnowledgeResourceKinds.Projection,
                Metadata = new() { Name = projection },
                ScopeRef = workspace,
                Definition = new()
                {
                    DisplayName = "Pinned profile",
                    Enabled = false,
                    ProjectionFlow = new() { Name = KnowledgePlatformResourceProvisioner.ProjectionFlowName, ScopeRef = ResourceScopeRef.Instance },
                    DataSources =
                    [
                        new() { Name = "first", DataSource = new(source, workspace) },
                        new() { Name = "optional", DataSource = new(source, workspace), Required = false },
                        new() { Name = "last", DataSource = new(source, workspace) }
                    ]
                }
            }, default);
        }

        using var client = factory.CreateClient();
        SelectConsoleContext(client, workspace);
        var path = $"/api/projections/{projection}/readiness?scopeRef={Uri.EscapeDataString(workspace.Value)}";
        var before = await ReadAsync("knowledge_projection_acquisition_missing");
        Assert.AreEqual(before.Issues[0], before.Issues[1]);
        Assert.IsNotNull(before.DataSources![0].DataSourceUid);

        using (scopes.PushSystem())
        {
            var current = (await profiles.GetAsync(ns, profile, workspace, default))!;
            var next = current.Value.Definition with { Description = "Second revision", Version = "2.0.0" };
            _ = await profiles.PutAsync(ns, profile, workspace, next, current.ETag, default);
            _ = await profiles.PublishAsync(ns, profile, workspace, new("2.0.0", Activate: true), default);
        }

        var stale = await ReadAsync("knowledge_projection_data_source_profile_stale");
        foreach (var binding in stale.DataSources!)
        {
            Assert.IsNull(binding.DataSourceUid);
            Assert.IsNull(binding.DataSourceScopeRef);
            Assert.AreEqual($"Pinned Data Source Profile dependency for binding '{binding.Name}' is stale.", binding.Issue);
        }

        async Task<KnowledgeSourceReadiness> ReadAsync(string code)
        {
            using var response = await client.GetAsync(path);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
            var json = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.IsFalse(json.TryGetProperty("issueDetails", out _));
            foreach (var row in json.GetProperty("dataSources").EnumerateArray())
            {
                Assert.IsFalse(row.TryGetProperty("issueDetail", out _));
                Assert.AreEqual(code, row.GetProperty("issueCode").GetString());
            }
            var result = json.Deserialize<KnowledgeSourceReadiness>(JsonSerializerOptions.Web)!;
            Assert.IsFalse(result.Ready);
            Assert.HasCount(3, result.Issues);
            CollectionAssert.AreEqual(new[] { code, code, "knowledge_projection_source_disabled" }, result.IssueCodes.ToArray());
            Assert.AreEqual("KnowledgeSource is disabled.", result.Issues[2]);
            var rows = result.DataSources!;
            CollectionAssert.AreEqual(new[] { "first", "optional", "last" }, rows.Select(row => row.Name).ToArray());
            Assert.IsTrue(rows.All(row => !row.Ready && row.IssueCode == code));
            Assert.AreEqual(rows[0].Issue, result.Issues[0]);
            Assert.AreEqual(rows[2].Issue, result.Issues[1]);
            return result;
        }
    }

    [TestMethod]
    public void ReadinessCodesPreserveDiagnosticPositions()
    {
        var options = JsonSerializerOptions.Web;
        var legacy = JsonSerializer.Deserialize<KnowledgeSourceReadiness>("""
            {"ready":false,"enabled":true,"issues":["legacy"],"dataSources":[{"name":"old","ready":false,"issue":"legacy"}]}
            """, options)!;
        Assert.IsEmpty(legacy.IssueCodes);
        Assert.IsNull(legacy.DataSources!.Single().IssueCode);
        Assert.AreEqual("legacy", legacy.Issues.Single());

        var uid = Guid.NewGuid();
        var detail = new KnowledgeProposalIssue("first", new("private-input", ResourceScopeRef.Instance), uid);
        var readiness = new KnowledgeSourceReadiness(false, true, null, ["same", "same", "other"],
            DataSources: [new("input", null, null, false, "same", null) { IssueDetail = detail }])
        {
            IssueDetails = [detail, new("second")]
        };
        var json = JsonSerializer.SerializeToElement(readiness, options);
        var codes = json.GetProperty("issueCodes");
        Assert.AreEqual(3, codes.GetArrayLength());
        Assert.AreEqual("first", codes[0].GetString());
        Assert.AreEqual("second", codes[1].GetString());
        Assert.AreEqual(JsonValueKind.Null, codes[2].ValueKind);
        Assert.AreEqual("first", json.GetProperty("dataSources")[0].GetProperty("issueCode").GetString());
        Assert.DoesNotContain("private-input", json.GetRawText());
        Assert.DoesNotContain(uid.ToString("D"), json.GetRawText());
    }
}
