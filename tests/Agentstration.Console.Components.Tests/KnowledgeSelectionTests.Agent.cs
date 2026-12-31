using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;

namespace Agentstration.Web.Tests;

public sealed partial class KnowledgeSelectionTests
{
    private static AgentEditorModel AgentDraft(KnowledgeApi api)
    {
        var binding = api.VisibleBinding;
        var offer = binding.ToolOfferPublications.Single();
        var operation = offer.Operations.Single();
        return new AgentEditorModel
        {
            Name = "reader",
            RuntimeProfileName = "runtime",
            ModelProfileName = "profile",
            Knowledge = [new("support", true, new(new(ResourceScopeRef.Instance, binding.Namespace, binding.Kind, binding.Name), binding.Uid),
                ToolOfferDigest: offer.Digest, Operations: [new(operation.UnitUid, operation.Name)])],
            PrivateStores = [new(Guid.NewGuid(), "memoire", new(null,
                new(new(ResourceScopeRef.Instance, ResourceNamespace.Default, StoreProfileKinds.Version, "profile"), Guid.NewGuid(), "digest"),
                new(StoreVisibility.Private, StoreLifetime.Durable, InitiatorIsolationMode.PerInitiatorIdentity)),
                [new("recall"), new("retain")], "support")]
        };
    }

    private static HttpResponseMessage PreviewResponse(params string[] names) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new AgentKnowledgePreview([], names.Select(name =>
            new AgentKnowledgeToolPreview(name, "Description", JsonSerializer.SerializeToElement(new { type = "object" }), null, false)).ToArray(), []))
        };

    [TestMethod]
    public async Task AgentAutomaticallySeparatesKnowledgeFromPrivateMemoryAndPreservesTheTarget()
    {
        using var locale = new TestCultureScope("fr-FR");
        using var api = new KnowledgeApi { WithOfferOperations = true };
        using var context = Console(api);
        var model = AgentDraft(api);
        var original = model.PrivateStores.Single();
        api.Preview = (_, _) => Task.FromResult(PreviewResponse("support_alpha_published_query", "support_memoire_recall", "support_memoire_retain"));
        var knowledge = context.Render<AgentKnowledgeConfiguration>(p => p.Add(c => c.Model, model)
            .Add(c => c.Scope, ResourceScopeRef.Instance));
        StringAssert.Contains(knowledge.Markup, "support_alpha_published_query");
        Assert.DoesNotContain("support_memoire_recall", knowledge.Markup);
        Assert.AreEqual(1, knowledge.FindAll("summary.result").Count);
        Assert.AreEqual("1 Tool", knowledge.Find(".tool-total .total").TextContent);
        Assert.IsEmpty(knowledge.FindAll(".tool-details"));
        await knowledge.Find("summary.result").ClickAsync(new());
        Assert.IsTrue(knowledge.Find(".tool-disclosure").HasAttribute("open"));
        Assert.AreEqual("Description", knowledge.Find(".operation .tool-details p").TextContent);
        Assert.IsFalse(knowledge.Find(".tool-details details").HasAttribute("open"));
        StringAssert.Contains(knowledge.Find(".tool-details pre").TextContent, "\n  \"type\": \"object\"");
        await knowledge.Find("summary.result").ClickAsync(new());
        Assert.IsEmpty(knowledge.FindAll(".tool-details"));
        await knowledge.Find(".assignment-actions .button-secondary").ClickAsync(new());
        await knowledge.Find("dialog input:not([type=checkbox])").InputAsync("changed");
        await knowledge.Find("dialog .button-primary").ClickAsync(new());
        Assert.IsNotNull(knowledge.Find("dialog [role=alert]"));
        Assert.AreEqual("support", model.Knowledge.Single().Key);
        await knowledge.Find("dialog .button-secondary").ClickAsync(new());
        var memory = context.Render<AgentKnowledgeConfiguration>(p => p.Add(c => c.Model, model)
            .Add(c => c.Scope, ResourceScopeRef.Instance).Add(c => c.Memory, true));
        Assert.AreEqual(2, memory.FindAll("summary.result").Count);
        Assert.AreEqual("Rechercher des souvenirs", memory.Find(".selection strong").TextContent);
        Assert.AreEqual("2 Tools", memory.Find(".tool-total .total").TextContent);
        StringAssert.Contains(memory.Markup, "support_memoire_retain");
        Assert.DoesNotContain("support_alpha_published_query", memory.Markup);
        await memory.Find(".assignment-heading button").ClickAsync(new());
        await memory.Find("dialog select").ChangeAsync("");
        api.Preview = (_, _) => Task.FromResult(PreviewResponse("memoire_recall", "memoire_retain"));
        await memory.Find("dialog .button-primary").ClickAsync(new());
        Assert.AreEqual("memoire_recall", memory.Find(".result code").TextContent);
        var reloaded = AgentEditorModel.FromRequest(model.ToRequest());
        Assert.AreEqual(original with { KnowledgeKey = null }, reloaded.PrivateStores.Single());
        memory.Render(p => p.Add(c => c.ReadOnly, true));
        Assert.IsEmpty(memory.FindAll(".assignment-heading button"));
        await memory.Find("summary.result").ClickAsync(new());
        Assert.IsNotNull(memory.Find(".tool-details pre"));
    }

    [TestMethod]
    public async Task BindingDrawerEditsOnlyOneAssignmentAndDiscardsCancelledChanges()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { WithOfferOperations = true };
        using var context = Console(api);
        var model = AgentDraft(api);
        var first = model.Knowledge.Single();
        model.Knowledge = [first, first with { Key = "second" }];
        api.Preview = (_, _) => Task.FromResult(PreviewResponse("support_alpha_published_query", "second_alpha_published_query"));
        var page = context.Render<AgentKnowledgeConfiguration>(p => p.Add(c => c.Model, model).Add(c => c.Scope, ResourceScopeRef.Instance));
        Assert.AreEqual(2, page.FindAll("summary.result").Count);
        Assert.IsTrue(page.FindAll(".tool-total .total").All(element => element.TextContent == "1 Tool"));
        await page.FindAll(".assignment-actions .button-secondary")[1].ClickAsync(new());
        await page.Find("dialog input:not([type=checkbox])").InputAsync("third");
        StringAssert.Contains(page.Find("dialog .names").TextContent, "third_alpha_published_query");
        await page.Find("[data-modal-close]").ClickAsync(new());
        Assert.AreEqual("second", model.Knowledge[1].Key);
        await page.FindAll(".assignment-actions .button-secondary")[1].ClickAsync(new());
        await page.Find("dialog input:not([type=checkbox])").InputAsync("changed");
        api.Preview = (_, _) => Task.FromResult(PreviewResponse("support_alpha_published_query", "changed_alpha_published_query"));
        await page.Find("dialog .button-primary").ClickAsync(new());
        Assert.AreSame(first, model.Knowledge[0]);
        Assert.AreEqual("changed", model.Knowledge[1].Key);
        Assert.AreEqual("changed_alpha_published_query", page.FindAll(".result code")[1].TextContent);
    }

    [TestMethod]
    public async Task AgentRejectsStalePreviewAndCanRecoverAfterFailure()
    {
        using var locale = new TestCultureScope("en-US");
        using var api = new KnowledgeApi { WithOfferOperations = true };
        using var context = Console(api);
        var model = AgentDraft(api);
        var pending = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        api.Preview = (_, _) => pending.Task;
        var page = context.Render<AgentKnowledgeConfiguration>(p => p.Add(c => c.Model, model)
            .Add(c => c.Scope, ResourceScopeRef.Instance));
        api.Preview = (_, _) => Task.FromResult(PreviewResponse());
        await page.Find(".selection input").ChangeAsync(false);
        pending.SetResult(PreviewResponse("support_alpha_published_query"));
        page.WaitForAssertion(() => StringAssert.Contains(page.Find("[role=status]").TextContent, "No Tools"));
        Assert.IsEmpty(page.FindAll("summary.result"));
        api.Preview = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
        await page.Find(".selection input").ChangeAsync(true);
        Assert.IsNotNull(page.Find("[role=alert]"));
        api.Preview = (_, _) => Task.FromResult(PreviewResponse("support_alpha_published_query"));
        await page.Find("button.button-secondary").ClickAsync(new());
        Assert.AreEqual("support_alpha_published_query", page.Find(".result code").TextContent);
    }
}
