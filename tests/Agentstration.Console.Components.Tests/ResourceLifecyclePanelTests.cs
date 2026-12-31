using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Console;
using Bunit;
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

        panel.FindAll("input")[0].Input(replacement.Uid.ToString("D"));
        panel.FindAll("input")[1].Input(replacement.Version!);
        panel.FindAll("button").Single(item => item.TextContent.Trim() == "Check replacement").Click();
        Assert.IsEmpty(client.Changes);
        StringAssert.Contains(panel.Markup, "successor");
        panel.FindAll("button").Single(item => item.TextContent.Trim() == "Set replacement").Click();

        Assert.AreEqual(new ResourceLifecycleChange(target, ResourceLifecycleOperation.SetReplacement, replacement), client.Changes.Single().Change);
    }

    private static ResourceLifecycleTarget Target() => new(Guid.NewGuid(),
        new(ResourceScopeRef.Workspace(Guid.NewGuid()), ResourceNamespace.Default, "Flow", "approved"), "1.0.0");

    private sealed class ClientStub(ResourceLifecycleSnapshot snapshot, ResourceLifecycleTarget? replacement = null) : IResourceLifecycleClient
    {
        public List<(ResourceLifecycleChange Change, string? ETag)> Changes { get; } = [];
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

        public Task<ResourceLifecyclePage> GetPageAsync(ResourceScopeRef scope, int offset, int limit, CancellationToken cancellationToken) =>
            throw new AssertFailedException("The identity panel does not load the inventory.");

        public Task<ResourceLifecycleSnapshot> ChangeAsync(ResourceLifecycleChange change, string? etag, CancellationToken cancellationToken)
        {
            Changes.Add((change, etag));
            return Task.FromResult(snapshot with { State = snapshot.State with { IsListed = true } });
        }
    }
}
