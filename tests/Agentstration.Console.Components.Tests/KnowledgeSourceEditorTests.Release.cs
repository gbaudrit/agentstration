using System.Net;
using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSourceEditorTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void ProjectionSavesOnlyTheSelectedReleaseAndPreservesAnUnavailableReference(bool historical)
    {
        using var culture = new TestCultureScope(historical ? "fr-FR" : "en-US");
        var source = ProjectedSource();
        var reference = new KnowledgeVersionReference(new(DataSourceScope, source.Namespace, KnowledgeKinds.Version,
            "knowledge-exact"), Guid.NewGuid(), "sha256:example");
        if (historical) source = source with { Definition = source.Definition with { KnowledgeVersion = reference } };
        var client = new KnowledgeClientStub(source);
        using var context = CreateContext(client);
        using var http = new HttpClient(new ReleaseChoices(source, reference, historical)) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddSingleton(new KnowledgeDefinitionsApiClient(http));
        var page = context.Render<KnowledgeSourceEditor>(p => p.Add(c => c.Name, source.Name).Add(c => c.Embedded, true));
        if (historical)
        {
            page.WaitForElement("[data-testid=projection-release] option[disabled]");
            page.Find("[data-testid=knowledge-source-display-name]").Change("Nouvelle description");
        }
        else
        {
            page.WaitForElement("[data-testid=projection-choose-release]").Click();
            var options = page.WaitForElements("[data-testid=projection-release] option", 2);
            Assert.HasCount(2, options);
            StringAssert.Contains(options[1].TextContent, "articles · 1.0.0");
            page.Find("[data-testid=projection-release]").Change(options[1].GetAttribute("value"));
        }
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, reference.Digest));
        page.Find("[data-testid=knowledge-source-save]").Click();
        page.WaitForAssertion(() => Assert.AreEqual(reference, client.UpdatedRequest?.Properties.KnowledgeVersion));
    }

    private sealed class ReleaseChoices(ProjectionResource source, KnowledgeVersionReference reference, bool historical) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual($"/api/knowledge/projections/{source.Name}/releases", request.RequestUri!.AbsolutePath);
            StringAssert.Contains(request.RequestUri.Query, $"uid={source.Uid:D}");
            KnowledgeVersionResource Release(Guid producer) => new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = DataSourceScope,
                Kind = KnowledgeKinds.Version,
                Metadata = new() { Name = reference.Address.Name },
                Uid = reference.Uid,
                Digest = reference.Digest,
                Version = "1.0.0",
                Knowledge = new(DataSourceScope, source.Namespace, KnowledgeKinds.Knowledge, "articles"),
                KnowledgeUid = Guid.NewGuid(),
                DisplayName = "Articles",
                PublishedAt = DateTimeOffset.UnixEpoch,
                Units = [],
                Manifest = new([]),
                Components = [new("articles", "titles", Guid.NewGuid(), Guid.NewGuid(), "defaults")
                    { ProjectionUid = producer }]
            };
            var page = new PagedResponse<KnowledgeVersionResource>(historical ? [] : [Release(Guid.NewGuid()), Release(source.Uid)], null);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(page) });
        }
    }
}
