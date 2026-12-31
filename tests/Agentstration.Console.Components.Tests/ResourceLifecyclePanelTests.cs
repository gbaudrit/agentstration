using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ResourceLifecyclePanelTests
{
    [TestMethod]
    [DataRow("en-US", "Unlisted", "Deprecated", "Relist")]
    [DataRow("fr-FR", "Dérépertoriée", "Déconseillée", "Répertorier")]
    public void RelistingKeepsDeprecationAndUsesTheExactSnapshot(string culture, string unlisted, string deprecated, string relist)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var target = Target();
        var client = new ClientStub(new(new(target, IsListed: false, IsDeprecated: true), "\"saved\"") { CanManage = true });
        context.Services.AddSingleton<IResourceLifecycleClient>(client);
        var panel = context.Render<ResourceLifecyclePanel>(parameters => parameters
            .Add(item => item.Uid, target.Uid).Add(item => item.ExpectedAddress, target.Address)
            .Add(item => item.Version, target.Version).Add(item => item.PermitChanges, true));

        StringAssert.Contains(panel.Find("[data-testid=lifecycle-state]").TextContent, unlisted);
        panel.FindAll("button").Single(item => item.TextContent.Trim() == relist).Click();
        var command = client.Changes.Single();
        Assert.AreEqual(new ResourceLifecycleChange(target, ResourceLifecycleOperation.List), command.Change);
        Assert.AreEqual("\"saved\"", command.ETag);
        StringAssert.Contains(panel.Find("[data-testid=lifecycle-state]").TextContent, deprecated);
    }

    [TestMethod]
    [DataRow(false, true)]
    [DataRow(true, false)]
    public void SavedIdentityAndServerPermissionsBothGateLifecycleCommands(bool permitChanges, bool canManage)
    {
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var target = Target();
        context.Services.AddSingleton<IResourceLifecycleClient>(new ClientStub(new(new(target, IsListed: false, IsDeprecated: true), null)
        { CanManage = canManage }));
        var panel = context.Render<ResourceLifecyclePanel>(parameters => parameters
            .Add(item => item.Uid, target.Uid).Add(item => item.Version, target.Version).Add(item => item.PermitChanges, permitChanges));

        Assert.IsEmpty(panel.FindAll("button"));
        Assert.IsNotNull(panel.Find("[data-testid=lifecycle-state]"));
    }

    [TestMethod]
    public void PublisherDeprecationKeepsRelistingAndReplacementAvailable()
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var target = Target();
        var replacement = new ResourceLifecycleTarget(Guid.NewGuid(), target.Address, "2.0.0");
        var client = new ClientStub(new(new(target, IsListed: false, IsDeprecated: true, Replacement: replacement), null)
        {
            CanManage = true,
            PublisherDeprecated = true
        });
        context.Services.AddSingleton<IResourceLifecycleClient>(client);
        var panel = context.Render<ResourceLifecyclePanel>(parameters => parameters
            .Add(item => item.Uid, target.Uid).Add(item => item.Version, target.Version).Add(item => item.PermitChanges, true));

        var buttons = panel.FindAll("button").Select(item => item.TextContent.Trim()).ToArray();
        CollectionAssert.Contains(buttons, "Relist");
        CollectionAssert.Contains(buttons, "Remove replacement");
        CollectionAssert.Contains(buttons, "Check replacement");
        CollectionAssert.DoesNotContain(buttons, "Remove deprecation");
    }

    [TestMethod]
    public void ReplacementRequiresAnExplicitReviewOfTheExactPublication()
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var target = Target();
        var replacement = new ResourceLifecycleTarget(Guid.NewGuid(), target.Address with { Name = "successor" }, "2.0.0");
        var client = new ClientStub(new(new(target, IsDeprecated: true), null) { CanManage = true }, replacement);
        context.Services.AddSingleton<IResourceLifecycleClient>(client);
        var panel = context.Render<ResourceLifecyclePanel>(parameters => parameters
            .Add(item => item.Uid, target.Uid).Add(item => item.Version, target.Version).Add(item => item.PermitChanges, true));

        var uidInput = panel.Find("[data-testid=lifecycle-replacement-uid]");
        var versionInput = panel.Find("[data-testid=lifecycle-replacement-version]");
        Assert.AreEqual("36", uidInput.GetAttribute("maxlength"));
        Assert.AreEqual("128", versionInput.GetAttribute("maxlength"));
        Assert.AreEqual("Replacement resource UID", panel.Find($"label[for='{uidInput.Id}']").TextContent.Trim());
        Assert.AreEqual("Replacement version", panel.Find($"label[for='{versionInput.Id}']").TextContent.Trim());
        uidInput.Input(replacement.Uid.ToString("D"));
        versionInput.Input(replacement.Version!);
        panel.FindAll("button").Single(item => item.TextContent.Trim() == "Check replacement").Click();
        Assert.IsEmpty(client.Changes);
        StringAssert.Contains(panel.Markup, "successor");
        versionInput.Input("");
        Assert.IsFalse(panel.FindAll("button").Any(item => item.TextContent.Trim() == "Set replacement"));
        Assert.IsTrue(panel.FindAll("button").Single(item => item.TextContent.Trim() == "Check replacement").HasAttribute("disabled"));
        versionInput.Input(replacement.Version!);
        panel.FindAll("button").Single(item => item.TextContent.Trim() == "Check replacement").Click();
        panel.FindAll("button").Single(item => item.TextContent.Trim() == "Set replacement").Click();

        Assert.AreEqual(new ResourceLifecycleChange(target, ResourceLifecycleOperation.SetReplacement, replacement), client.Changes.Single().Change);
    }

    [TestMethod]
    public async Task AdminInventoryReopensAnUnlistedPublicationAtItsExactScopeAndVersion()
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var target = Target();
        var client = new ClientStub(new(new(target, IsListed: false, IsDeprecated: true), "\"saved\"") { CanManage = true }, inventory: true);
        context.Services.AddSingleton<IResourceLifecycleClient>(client);
        var state = new ConsoleContextState(new InventoryContextProvider(target.Address.ScopeRef));
        context.Services.AddSingleton(state);
        await state.EnsureLoadedAsync(default);
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo("/resource-lifecycle");
        var inventory = context.Render<ResourceLifecycleInventory>();
        inventory.WaitForAssertion(() =>
        {
            Assert.AreEqual(target.Address.ScopeRef, client.RequestedScope);
            Assert.Contains("Unlisted", inventory.Markup);
        });
        var rowLink = inventory.FindAll("a[href]").Single(link => link.GetAttribute("href")!.Contains(target.Uid.ToString("D"), StringComparison.Ordinal));
        var href = rowLink.GetAttribute("href")!;
        var address = QueryHelpers.ParseQuery(navigation.ToAbsoluteUri(href).Query);
        Assert.AreEqual(target.Uid, Guid.Parse(address["uid"].ToString()));
        Assert.AreEqual(target.Version, address["version"].ToString());
        await inventory.InvokeAsync(() => navigation.NavigateTo(href));
        inventory.WaitForAssertion(() => Assert.IsNotNull(inventory.Find("[data-testid=lifecycle-state]")));
        inventory.FindAll("button").Single(item => item.TextContent.Trim() == "Relist").Click();
        Assert.AreEqual(new ResourceLifecycleChange(target, ResourceLifecycleOperation.List), client.Changes.Single().Change);
    }

    private sealed class InventoryContextProvider(ResourceScopeRef owner) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ConsoleContextSnapshot(
            Guid.NewGuid(), "Operator", Guid.NewGuid(), "tenant", "Tenant", owner.TargetId!.Value, "workspace", "Workspace",
            new HashSet<string> { "resources/read", "resources/write" }, []));
    }

    private static ResourceLifecycleTarget Target() => new(Guid.NewGuid(),
        new(ResourceScopeRef.Workspace(Guid.NewGuid()), ResourceNamespace.Default, "Flow", "approved"), "1.0.0");

    private sealed class ClientStub(ResourceLifecycleSnapshot snapshot, ResourceLifecycleTarget? replacement = null, bool inventory = false) : IResourceLifecycleClient
    {
        public List<(ResourceLifecycleChange Change, string? ETag)> Changes { get; } = [];
        public ResourceScopeRef? RequestedScope { get; private set; }
        public Task<ResourceLifecycleSnapshot> GetAsync(Guid uid, string? version, CancellationToken cancellationToken)
        {
            if (replacement is not null && uid == replacement.Uid)
            {
                Assert.AreEqual(replacement.Version, version);
                return Task.FromResult(new ResourceLifecycleSnapshot(new(replacement), null));
            }
            Assert.AreEqual(snapshot.State.Target.Uid, uid);
            Assert.AreEqual(snapshot.State.Target.Version, version);
            return Task.FromResult(snapshot);
        }

        public Task<ResourceLifecyclePage> GetPageAsync(ResourceScopeRef scope, int offset, int limit, CancellationToken cancellationToken)
        {
            if (!inventory) throw new AssertFailedException("The identity panel does not load the inventory.");
            RequestedScope = scope;
            Assert.AreEqual(0, offset);
            Assert.AreEqual(50, limit);
            return Task.FromResult(new ResourceLifecyclePage([snapshot], null));
        }

        public Task<ResourceLifecycleSnapshot> ChangeAsync(ResourceLifecycleChange change, string? etag, CancellationToken cancellationToken)
        {
            Changes.Add((change, etag));
            return Task.FromResult(snapshot with { State = snapshot.State with { IsListed = true } });
        }
    }
}
