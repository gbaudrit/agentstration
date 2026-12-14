using System.Net;
using System.Net.Http.Json;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class KnowledgeDefinitionApiTests : ModelManagementApiTestBase
{
    [TestMethod]
    public async Task PublicationsKeepPortableUnitsAndTheirStableIdentitiesAcrossDefinitionEdits()
    {
        await using var factory = Factory();
        using var client = factory.CreateClient();
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var documentation = new KnowledgeUnitDefinition("documentation", "Project documentation", true, new([]));
        var preferences = new KnowledgeUnitDefinition("preferences", "User preferences", false,
            new([new("recall")], InitiatorIsolationMode.PerInitiatorIdentity));
        var definition = new KnowledgeDefinition("Development Project", [documentation, preferences]);
        using var invalid = await client.PostAsJsonAsync("/api/knowledge", new CreateKnowledgeRequest("invalid-project",
            definition with { Units = [documentation, documentation] }, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);

        using var created = await client.PostAsJsonAsync("/api/knowledge",
            new CreateKnowledgeRequest("development-project", definition, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        var originalResource = (await created.Content.ReadFromJsonAsync<KnowledgeResource>())!;
        using var firstResponse = await PublishAsync(client, "1.0.0", created.Headers.ETag!.ToString());
        Assert.AreEqual(HttpStatusCode.Created, firstResponse.StatusCode, await firstResponse.Content.ReadAsStringAsync());
        var first = (await firstResponse.Content.ReadFromJsonAsync<KnowledgeVersionResource>())!;
        Assert.AreEqual(originalResource.Uid, first.KnowledgeUid);
        Assert.HasCount(2, first.Units);
        Assert.IsTrue(first.Units.All(unit => unit.Uid != Guid.Empty));

        var updated = definition with { Units = [documentation with { Description = "Current project documentation" }, preferences] };
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/knowledge/development-project?scopeRef=%2Finstance")
        { Content = JsonContent.Create(updated) };
        request.Headers.IfMatch.Add(created.Headers.ETag!);
        using var response = await client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        using var secondResponse = await PublishAsync(client, "2.0.0", response.Headers.ETag!.ToString());
        Assert.AreEqual(HttpStatusCode.Created, secondResponse.StatusCode, await secondResponse.Content.ReadAsStringAsync());
        var second = (await secondResponse.Content.ReadFromJsonAsync<KnowledgeVersionResource>())!;
        Assert.AreNotEqual(first.Uid, second.Uid);
        Assert.AreNotEqual(first.Digest, second.Digest);
        CollectionAssert.AreEqual(first.Units.Select(unit => unit.Uid).ToArray(), second.Units.Select(unit => unit.Uid).ToArray());
        var retained = await client.GetFromJsonAsync<KnowledgeVersionResource>("/api/knowledge/development-project/versions/1.0.0?scopeRef=%2Finstance");
        Assert.AreEqual(KnowledgeDefinitionService.Reference(first), KnowledgeDefinitionService.Reference(retained!));
        Assert.AreEqual("Project documentation", retained!.Units.Single(unit => unit.Definition.Key == documentation.Key).Definition.Description);
    }

    private static async Task<HttpResponseMessage> PublishAsync(HttpClient client, string version, string etag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/knowledge/development-project/versions/{version}?scopeRef=%2Finstance");
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }
}
