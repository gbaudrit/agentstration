using System.Net;
using System.Net.Http.Json;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed partial class KnowledgeApiTests : ModelManagementApiTestBase
{
    private static WebApplicationFactory<Program> host = null!;

    [ClassInitialize]
    public static void InitializeHost(TestContext _) => host = Factory();

    [ClassCleanup]
    public static async Task DisposeHostAsync() => await host.DisposeAsync();

    [TestMethod]
    public async Task PublicationsKeepPortableUnitsAndTheirStableIdentitiesAcrossDefinitionEdits()
    {
        using var client = host.CreateClient();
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
        using var firstResponse = await PublishAsync(client, "development-project", "1.0.0", created.Headers.ETag!.ToString());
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
        using var secondResponse = await PublishAsync(client, "development-project", "2.0.0", response.Headers.ETag!.ToString());
        Assert.AreEqual(HttpStatusCode.Created, secondResponse.StatusCode, await secondResponse.Content.ReadAsStringAsync());
        var second = (await secondResponse.Content.ReadFromJsonAsync<KnowledgeVersionResource>())!;
        Assert.AreNotEqual(first.Uid, second.Uid);
        Assert.AreNotEqual(first.Digest, second.Digest);
        CollectionAssert.AreEqual(first.Units.Select(unit => unit.Uid).ToArray(), second.Units.Select(unit => unit.Uid).ToArray());
        var retained = await client.GetFromJsonAsync<KnowledgeVersionResource>("/api/knowledge/development-project/versions/1.0.0?scopeRef=%2Finstance");
        Assert.AreEqual(KnowledgeDefinitionService.Reference(first), KnowledgeDefinitionService.Reference(retained!));
        Assert.AreEqual("Project documentation", retained!.Units.Single(unit => unit.Definition.Key == documentation.Key).Definition.Description);
    }

    private static async Task<HttpResponseMessage> PublishAsync(HttpClient client, string name, string version, string etag)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"/api/knowledge/{name}/versions/{version}?scopeRef=%2Finstance");
        request.Headers.TryAddWithoutValidation("If-Match", etag);
        return await client.SendAsync(request);
    }

    [TestMethod]
    public async Task LocalBindingReportsMissingRequiredUnitAndRejectsPrivateOrUnknownTargets()
    {
        using var client = host.CreateClient();
        SelectConsoleContext(client, ResourceScopeRef.Instance);
        var definition = new KnowledgeDefinition("Projects",
        [
            new("documentation", "Project documentation", true, new([])),
            new("preferences", "Optional preferences", false, new([]))
        ]);
        using var created = await client.PostAsJsonAsync("/api/knowledge",
            new CreateKnowledgeRequest("binding-project", definition, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode, await created.Content.ReadAsStringAsync());
        using var published = await PublishAsync(client, "binding-project", "1.0.0", created.Headers.ETag!.ToString());
        var version = (await published.Content.ReadFromJsonAsync<KnowledgeVersionResource>())!;
        var policy = new StoreBindingPolicy(StoreVisibility.Shared, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorIdentity);
        var binding = new KnowledgeBindingDefinition(KnowledgeDefinitionService.Reference(version), policy, []);
        using var first = await client.PostAsJsonAsync("/api/knowledge-bindings",
            new CreateKnowledgeBindingRequest("project-alpha", binding, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode, await first.Content.ReadAsStringAsync());
        using var second = await client.PostAsJsonAsync("/api/knowledge-bindings",
            new CreateKnowledgeBindingRequest("project-beta", binding, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.Created, second.StatusCode, await second.Content.ReadAsStringAsync());
        Assert.AreNotEqual((await first.Content.ReadFromJsonAsync<KnowledgeBindingResource>())!.Uid,
            (await second.Content.ReadFromJsonAsync<KnowledgeBindingResource>())!.Uid);
        var status = await client.GetFromJsonAsync<KnowledgeBindingStatus>("/api/knowledge-bindings/project-alpha/readiness?scopeRef=%2Finstance");
        Assert.IsFalse(status!.CanInstantiate);
        Assert.HasCount(2, status.Units);
        Assert.IsTrue(status.Units.All(unit => unit.Readiness == KnowledgeUnitReadiness.Unbound));

        const string reviewPath = "/api/knowledge-bindings/project-alpha/tool-offers";
        const string scope = "?scopeRef=%2Finstance";
        var proposal = await client.GetFromJsonAsync<KnowledgeToolOfferProposal>(reviewPath + "/preview" + scope);
        Assert.IsNotNull(proposal);
        Assert.IsEmpty(proposal.Operations);
        using var forgedReview = new HttpRequestMessage(HttpMethod.Post, reviewPath + scope)
        {
            Content = JsonContent.Create(new KnowledgeToolOfferReview("stale", []))
        };
        forgedReview.Headers.IfMatch.Add(first.Headers.ETag!);
        using var refused = await client.SendAsync(forgedReview);
        Assert.AreEqual(HttpStatusCode.Conflict, refused.StatusCode);

        using var publishReview = new HttpRequestMessage(HttpMethod.Post, reviewPath + scope)
        {
            Content = JsonContent.Create(new KnowledgeToolOfferReview(proposal.Digest, []))
        };
        publishReview.Headers.IfMatch.Add(first.Headers.ETag!);
        using var accepted = await client.SendAsync(publishReview);
        Assert.AreEqual(HttpStatusCode.OK, accepted.StatusCode, await accepted.Content.ReadAsStringAsync());
        var offer = (await accepted.Content.ReadFromJsonAsync<KnowledgeToolOfferPublication>())!;
        var bindingAfterReview = (await client.GetFromJsonAsync<KnowledgeBindingResource>("/api/knowledge-bindings/project-alpha" + scope))!;
        Assert.AreEqual(offer.Digest, bindingAfterReview.ActiveToolOffer);
        Assert.AreEqual(proposal.Version, bindingAfterReview.ToolOfferPublications.Single().Version);

        using var privateBinding = await client.PostAsJsonAsync("/api/knowledge-bindings", new CreateKnowledgeBindingRequest(
            "private-project", binding with { Policy = policy with { Visibility = StoreVisibility.Private } }, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, privateBinding.StatusCode);

        using var invalidTarget = await client.PostAsJsonAsync("/api/knowledge-bindings", new CreateKnowledgeBindingRequest("foreign-target",
            binding with
            {
                Units = [new(version.Units[0].Uid, [], DataSource: new(new(ResourceScopeRef.Instance, ResourceNamespace.Default,
                "DataSource", "unavailable"), Guid.NewGuid(), 1))]
            }, ResourceScopeRef.Instance));
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, invalidTarget.StatusCode);
    }
}
