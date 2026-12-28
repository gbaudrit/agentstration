using Agentstration.Web.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class MarkdownViewerTests
{
    [TestMethod]
    [DataRow("fr-FR", "Texte brut", "Plein écran")]
    [DataRow("en-US", "Plain text", "Full screen")]
    public async Task SwitchesPresentationAndCopiesExactSource(string locale, string plain, string full)
    {
        using var culture = new TestCultureScope(locale);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/dialog.js").Mode = JSRuntimeMode.Loose;
        var copy = context.JSInterop.SetupModule("./_content/Agentstration.Web.Components/resource-ui.js");
        const string value = """
            ### **Chantiers de la Loire**

            * **Nantes** et ses environs
            * [Site du projet](https://example.org/nantes)

            #### Projets

            | Projet | État |
            | --- | --- |
            | Port de Nantes | En cours |

            ```json
            {"id": 42}
            ```
            """;
        copy.SetupVoid("copyText", value).SetVoidResult();
        var cut = context.Render<MarkdownViewer>(p => p.Add(c => c.Value, value).Add(c => c.Title, "Run"));
        Assert.AreEqual("Chantiers de la Loire", cut.Find("h3 strong").TextContent);
        Assert.AreEqual("Projets", cut.Find("h4").TextContent);
        Assert.HasCount(2, cut.FindAll("li"));
        Assert.AreEqual("Port de Nantes", cut.Find("td").TextContent);
        Assert.AreEqual("https://example.org/nantes", cut.Find("a").GetAttribute("href"));
        Assert.AreEqual("noopener noreferrer", cut.Find("a").GetAttribute("rel"));
        Assert.Contains("42", cut.Find("pre code").TextContent);
        await cut.Find(".copyable-value button").ClickAsync(new());
        copy.VerifyInvoke("copyText");
        await cut.FindAll(".markdown-modes button").Single(b => b.TextContent == plain).ClickAsync(new());
        Assert.AreEqual(value.ReplaceLineEndings("\n"), cut.Find("pre").TextContent.ReplaceLineEndings("\n"));
        await cut.Find($"button[aria-label='{full}']").ClickAsync(new());
        await cut.Find("dialog .markdown-modes button").ClickAsync(new());
        Assert.HasCount(1, cut.FindAll("dialog table"));
        await cut.Find("dialog [data-modal-close]").ClickAsync(new());
        Assert.IsEmpty(cut.FindAll("dialog"));
        Assert.HasCount(1, cut.FindAll("table"));
    }

    [TestMethod]
    public void LeavesHtmlImagesAndUnsafeLinksInertAndRefreshesTheContent()
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        const string value = """
            <script>alert(1)</script>
            <img src="https://example.org/pixel">
            ![illustration](https://example.org/pixel)
            [source](javascript:alert%281%29) <javascript:alert>
            [file](data:text/html,test) [relative](//example.org/)
            """;
        var cut = context.Render<MarkdownViewer>(p => p.Add(c => c.Value, value).Add(c => c.Title, "Run"));
        Assert.IsEmpty(cut.FindAll("a, img, script"));
        Assert.Contains("illustration", cut.Find(".markdown-body").TextContent);
        Assert.Contains("<script>", cut.Find(".markdown-body").TextContent);
        cut.Render(p => p.Add(c => c.Value, "**Updated**"));
        Assert.AreEqual("Updated", cut.Find(".markdown-body strong").TextContent);
        Assert.DoesNotContain("illustration", cut.Markup);
        cut.Render(p => p.Add(c => c.Value, new string('x', 300000)));
        Assert.AreEqual(300000, cut.Find(".markdown-source").TextContent.Length);
    }
}
