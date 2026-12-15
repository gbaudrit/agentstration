using System.Net;
using System.Net.Http.Json;
using Agentstration.Api.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed class KnowledgeDefinitionsPageTests
{
    [TestMethod]
    [DataRow("en-US", "Enter a native operation name", "asc.content/1:read_text")]
    [DataRow("fr-FR", "Saisissez un nom natif", "asc.content/1:1.0.0@read_text")]
    public async Task InvalidQualifiedOperationKeepsTheDraftUntilItIsCorrected(string culture, string message, string invalid)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext().WithCollectionPresentation().WithResourceListContext();
        using var handler = new Handler();
        using var http = new HttpClient(handler) { BaseAddress = new("https://agentstration.test/") };
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton(new KnowledgeDefinitionsApiClient(http));
        var page = context.Render<KnowledgeDefinitionsPage>();
        var fields = page.FindAll("input[type=text]");
        await fields[0].InputAsync(new() { Value = "Documentation" });
        await fields[2].InputAsync(new() { Value = "reference" });
        await fields[3].InputAsync(new() { Value = "Reference material" });
        await fields[4].InputAsync(new() { Value = invalid });
        StringAssert.Contains(page.Find(".validation-message").TextContent, message);
        Assert.IsTrue(page.Find("button.button-primary").HasAttribute("disabled"));
        Assert.IsNull(handler.Saved);
        await fields[4].InputAsync(new() { Value = "recall, asc.content/1@1.0.0:read_text" });
        Assert.IsEmpty(page.FindAll(".validation-message"));
        await page.Find("button.button-primary").ClickAsync(new());
        Assert.IsNotNull(handler.Saved);
        var unit = handler.Saved.Definition.Units.Single();
        Assert.AreEqual("reference", unit.Key);
        Assert.AreEqual("Reference material", unit.Description);
        CollectionAssert.AreEqual(new[] { new StoreOperationRequirement("recall"), new("read_text", "asc.content/1", "1.0.0") },
            unit.Requirements.Operations.ToArray());
    }

    private sealed class Handler : HttpMessageHandler
    {
        public CreateKnowledgeRequest? Saved { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.AreEqual("/api/knowledge", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Get)
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new PagedResponse<KnowledgeResource>([], null)) };
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Saved = await request.Content!.ReadFromJsonAsync<CreateKnowledgeRequest>(token);
            Assert.IsNotNull(Saved);
            var response = new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = JsonContent.Create(new KnowledgeResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = KnowledgeKinds.Knowledge,
                    Uid = Guid.NewGuid(),
                    Metadata = new() { Name = Saved.Name },
                    ScopeRef = Saved.ScopeRef,
                    Definition = Saved.Definition
                })
            };
            response.Headers.TryAddWithoutValidation("ETag", "\"saved\"");
            return response;
        }
    }
}
