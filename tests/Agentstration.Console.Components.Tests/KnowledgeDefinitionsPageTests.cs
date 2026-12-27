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
        var page = context.Render<KnowledgeDefinitionDetails>();
        await page.Find("[data-testid=knowledge-display-name]").InputAsync(new() { Value = "Documentation" });
        Assert.IsEmpty(page.FindAll("[data-testid=label-key]"));
        await page.Find("[data-testid=label-add]").ClickAsync(new());
        await page.Find("[data-testid=label-key]").InputAsync(new() { Value = "domain" });
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync(new());
        await page.Find("[data-testid=knowledge-unit-key]").InputAsync(new() { Value = "reference" });
        await page.Find("[data-testid=knowledge-unit-description]").InputAsync(new() { Value = "Reference material" });
        await page.Find("[data-testid=knowledge-unit-operations]").ChangeAsync(new() { Value = "recall" });
        await page.Find("[data-testid=knowledge-unit-operations]").ChangeAsync(new() { Value = "custom" });
        await page.Find("[data-testid=knowledge-unit-custom-operation]").InputAsync(new() { Value = invalid });
        StringAssert.Contains(page.Find("[data-testid=knowledge-operation-validation]").TextContent, message);
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync(new());
        Assert.IsTrue(page.Find("[data-testid=knowledge-create-submit]").HasAttribute("disabled"));
        Assert.IsNull(handler.Saved);
        await page.Find("[data-testid=creation-wizard-previous]").ClickAsync(new());
        await page.Find("[data-testid=knowledge-unit-custom-operation]").InputAsync(new() { Value = "asc.content/1@1.0.0:read_text" });
        await page.FindAll("button").Single(button => button.TextContent.Trim() is "Add operation" or "Ajouter l’opération").ClickAsync(new());
        await page.Find("[data-testid=creation-wizard-next]").ClickAsync(new());
        Assert.IsEmpty(page.FindAll("[data-testid=knowledge-operation-validation]"));
        await page.Find("[data-testid=knowledge-create-submit]").ClickAsync(new());
        Assert.IsNull(handler.Saved);
        Assert.IsFalse(page.Find("[data-step-id=identity]").HasAttribute("hidden"));
        await page.Find("[data-testid=label-value]").InputAsync(new() { Value = "docs" });
        await page.Find("[data-wizard-step=review]").ClickAsync(new());
        await page.Find("[data-testid=knowledge-create-submit]").ClickAsync(new());
        Assert.IsNotNull(handler.Saved);
        Assert.AreEqual("docs", handler.Saved.Tags?["domain"]);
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
