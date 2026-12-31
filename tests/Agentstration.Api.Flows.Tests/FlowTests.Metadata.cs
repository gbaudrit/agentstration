using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.Resources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Agentstration.Application.Tests;

public sealed partial class FlowTests
{
    [TestMethod]
    public async Task CurrentFlowLabelsAreProjectedAcrossPublicationsAndIsolatedByNamespace()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        const string flows = "/api/namespaces/team-a/flows";
        const string path = flows + "/shared-flow";
        foreach (var team in new[] { "team-a", "team-b" })
        {
            var ns = new ResourceNamespace(team);
            var request = new CreateFlowRequest("shared-flow", "Shared", "1.0.0", true,
                new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "sql-expert", Namespace: ResourceNamespace.Default)),
                new Dictionary<string, string> { ["functional"] = "preserved" })
            {
                Namespace = ns,
                Metadata = new ResourceMetadata
                {
                    Name = "shared-flow",
                    Namespace = ns,
                    Tags = new Dictionary<string, string> { ["team"] = team },
                    Annotations = new Dictionary<string, string> { ["note"] = "original" }
                }
            };
            using var created = await client.PostAsJsonAsync($"/api/namespaces/{team}/flows", request, JsonOptions);
            Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        }

        var publications = new Dictionary<string, FlowVersionResponse>();
        foreach (var version in new[] { "1.0.0", "1.1.0" })
        {
            if (publications.Count > 0)
            {
                using var owner = await client.GetAsync(path);
                var definition = (await owner.Content.ReadFromJsonAsync<FlowResponse>(JsonOptions))!;
                using var prepared = await PutFlowPartAsync(client, path, owner.Headers.ETag!.Tag,
                    new UpdateFlowRequest(definition.Description, version, definition.Enabled, definition.Definition, definition.Configuration));
                Assert.AreEqual(HttpStatusCode.OK, prepared.StatusCode, await prepared.Content.ReadAsStringAsync());
            }
            using var published = await client.PostAsJsonAsync(path + "/versions", new CreateFlowVersionRequest(version));
            Assert.AreEqual(HttpStatusCode.Created, published.StatusCode, await published.Content.ReadAsStringAsync());
            publications[version] = (await published.Content.ReadFromJsonAsync<FlowVersionResponse>(JsonOptions))!;
        }

        using var before = await client.GetAsync(path);
        var original = (await before.Content.ReadFromJsonAsync<FlowResponse>(JsonOptions))!;
        using var changed = await PutFlowPartAsync(client, path + "/metadata", original.MetadataETag,
            new { tags = new { }, annotations = new { note = "null" } });
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode, await changed.Content.ReadAsStringAsync());
        var saved = (await changed.Content.ReadFromJsonAsync<FlowResponse>(JsonOptions))!;
        Assert.AreNotEqual(original.MetadataETag, saved.MetadataETag);
        Assert.AreEqual(saved.MetadataETag, changed.Headers.ETag?.Tag);
        using var after = await client.GetAsync(path);
        Assert.AreEqual(before.Headers.ETag, after.Headers.ETag);
        Assert.AreEqual(original.UpdatedAt, saved.UpdatedAt);
        Assert.AreEqual(original.ActiveVersion, saved.ActiveVersion);
        Assert.AreEqual(original.Uid, saved.Uid);
        var listed = (await client.GetFromJsonAsync<FlowPageResponse>(flows, JsonOptions))!.Value.Single(f => f.Id == "shared-flow");
        Assert.AreEqual(saved.MetadataETag, listed.MetadataETag);
        Assert.AreEqual("null", listed.Metadata.Annotations["note"]);
        foreach (var (version, previous) in publications)
        {
            var read = (await client.GetFromJsonAsync<FlowVersionResponse>(path + "/versions/" + version, JsonOptions))!;
            Assert.AreEqual(0, read.Metadata.Tags.Count);
            Assert.AreEqual("null", read.Metadata.Annotations["note"]);
            Assert.AreEqual("preserved", read.Configuration["functional"]);
            Assert.AreEqual(previous.PublishedAt, read.PublishedAt);
            Assert.AreEqual(previous.DefinitionHash, read.DefinitionHash);
        }
        var other = (await client.GetFromJsonAsync<FlowResponse>("/api/namespaces/team-b/flows/shared-flow", JsonOptions))!;
        Assert.AreEqual("team-b", other.Metadata.Tags["team"]);
        Assert.AreEqual("original", other.Metadata.Annotations["note"]);
    }

    [TestMethod]
    public async Task FlowMetadataConflictsAndMalformedMapsLeaveTheDraftUntouched()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();
        const string path = "/api/flows/metadata-draft";
        using var created = await client.PostAsJsonAsync("/api/flows/drafts",
            new CreateFlowDraftRequest("metadata-draft", "Original", Template: "Empty"), JsonOptions);
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var draft = (await created.Content.ReadFromJsonAsync<FlowDraftResponse>(JsonOptions))!;
        foreach (var raw in new[] { """{"tags":null}""", """{"annotations":{"note":null}}""",
            """{"tags":{"k":"1","k":"2"}}""", """{"annotations":{"flow.contract":"invalid"}}""",
            """{"name":"other"}""", """{"tags":{"ok":"value"},"annotations":false}""" })
        {
            using var rejected = await PutFlowPartAsync(client, path + "/metadata", draft.MetadataETag,
                JsonSerializer.Deserialize<JsonElement>(raw));
            Assert.AreEqual(HttpStatusCode.BadRequest, rejected.StatusCode, raw);
        }
        using var changed = await PutFlowPartAsync(client, path + "/metadata", draft.MetadataETag, new { tags = new { team = "new" } });
        Assert.AreEqual(HttpStatusCode.OK, changed.StatusCode);
        using var stale = await PutFlowPartAsync(client, path + "/metadata", draft.MetadataETag, new { tags = new { } });
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        var command = new UpdateFlowDraftRequest("Updated", null, draft.Value.Configuration, draft.Value.Definition);
        using var mixed = await PutFlowPartAsync(client, path + "/draft", draft.ETag,
            command with { ExpectedMetadataETag = draft.MetadataETag });
        Assert.AreEqual(HttpStatusCode.PreconditionFailed, mixed.StatusCode);
        StringAssert.Contains(await mixed.Content.ReadAsStringAsync(), "flow_metadata_conflict");
        var current = (await client.GetFromJsonAsync<FlowDraftResponse>(path + "/draft", JsonOptions))!;
        Assert.AreEqual(draft.ETag, current.ETag);
        Assert.AreEqual(draft.Value.Revision, current.Value.Revision);
        Assert.AreEqual("Original", current.Value.DisplayName);
        Assert.AreEqual("new", current.Metadata.Tags["team"]);
        using var independent = await PutFlowPartAsync(client, path + "/draft", draft.ETag, command);
        Assert.AreEqual(HttpStatusCode.OK, independent.StatusCode);
        var next = (await independent.Content.ReadFromJsonAsync<FlowDraftResponse>(JsonOptions))!;
        Assert.AreEqual(current.MetadataETag, next.MetadataETag);
        Assert.AreEqual("new", next.Metadata.Tags["team"]);
        Assert.AreEqual("Updated", next.Value.DisplayName);
    }

    private static async Task<HttpResponseMessage> PutFlowPartAsync<T>(HttpClient client, string path, string etag, T body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, path) { Content = JsonContent.Create(body, options: JsonOptions) };
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }
}
