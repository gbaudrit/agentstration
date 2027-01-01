using Agentstration.Web.Components;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Components.Tests;

[TestClass]
public sealed class EditingDrawerTests
{
    [TestMethod]
    [DataRow("en-US", "Close editor")]
    [DataRow("fr-FR", "Fermer l’éditeur")]
    public async Task DrawerPreservesCallerContentAndGuardsBothClosePathsWhileBusy(string locale, string close)
    {
        using var culture = new TestCultureScope(locale);
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var closed = 0;
        var applied = 0;
        var cut = context.Render<EditingDrawer>(p => p.Add(c => c.IsOpen, true)
            .Add(c => c.Title, "Edit").Add(c => c.Subtitle, "First")
            .Add(c => c.ChildContent, "<input value='draft' />")
            .Add(c => c.Actions, builder =>
            {
                builder.OpenElement(0, "button");
                builder.AddAttribute(1, "onclick", Microsoft.AspNetCore.Components.EventCallback.Factory.Create(this, () => { applied++; }));
                builder.CloseElement();
            })
            .Add(c => c.OnClose, () => { closed++; }));
        var dialog = cut.Find("dialog");
        Assert.AreEqual("Edit", cut.Find("#" + dialog.GetAttribute("aria-labelledby")).TextContent);
        Assert.AreEqual("First", cut.Find("#" + dialog.GetAttribute("aria-describedby")).TextContent);
        await cut.Find(".drawer-actions button").ClickAsync(new());
        Assert.AreEqual(1, applied);
        Assert.AreEqual("draft", cut.Find("input").GetAttribute("value"));
        cut.Render(p => p.Add(c => c.Busy, true));
        Assert.IsTrue(cut.Find($"button[aria-label='{close}']").HasAttribute("disabled"));
        Assert.AreEqual(2, cut.FindAll("fieldset[disabled]").Count);
        await cut.Find("[data-modal-close]").ClickAsync(new());
        Assert.AreEqual(0, closed);
        cut.Render(p => p.Add(c => c.Busy, false));
        await cut.Find($"button[aria-label='{close}']").ClickAsync(new());
        Assert.AreEqual(1, closed);
        cut.Render(p => p.Add(c => c.IsOpen, false));
        Assert.IsEmpty(cut.FindAll("dialog"));
        cut.Render(p => p.Add(c => c.IsOpen, true).Add(c => c.ChildContent, "<p>Other</p>"));
        Assert.IsEmpty(cut.FindAll("input"));
        Assert.AreEqual(1, applied);
    }
}
