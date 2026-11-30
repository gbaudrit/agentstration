using System.Net;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class ResourceRelatedAccessPanelTests
{
    [TestMethod]
    [DataRow("en-US", "Tenant or Workspace", "Access to governed resources", "Permission pending")]
    [DataRow("fr-FR", "Tenant ou Workspace", "Accès aux ressources gouvernées", "Autorisation en attente")]
    public void ScopePickerAndPendingStateAreLocalizedWithoutWriting(string culture, string picker, string title, string pendingLabel)
    {
        using var cultureScope = new TestCultureScope(culture);
        var fixture = new Fixture();
        using var context = Context(fixture);
        var page = Render(context, fixture);
        StringAssert.Contains(page.Markup, picker);
        Assert.AreEqual(title, page.Find("h2").TextContent);
        Assert.HasCount(2, page.FindAll("select optgroup"));
        Assert.IsEmpty(page.FindAll($"select option[value='{fixture.OtherTenant.Value}']"), "An ineligible Tenant must not become selectable through its eligible Workspace.");
        Assert.HasCount(1, page.FindAll($"select option[value='{fixture.DirectWorkspace.Value}']"));
        page.Find("[data-testid=resource-related-scope]").Change(fixture.Tenant.Value);
        Assert.HasCount(2, page.FindAll(".related-access-row"));
        Switch(page, fixture.Tenant).Change(true);
        StringAssert.Contains(Row(page, fixture.Tenant).TextContent, pendingLabel);
        StringAssert.Contains(Row(page, fixture.Tenant).TextContent, "0/3");
        Assert.IsEmpty(fixture.Writes, "Changing a switch must not save or invent effective permission counts.");
    }

    [TestMethod]
    public void FilteringRetainsTheExactScopesSwitchInsteadOfReusingAnotherScopesControl()
    {
        var fixture = new Fixture();
        using var context = Context(fixture);
        var page = Render(context, fixture);
        FormCheckbox DirectSwitch() => page.FindComponents<FormCheckbox>()
            .Single(component => component.Find("input").GetAttribute("aria-label") == "Direct workspace").Instance;
        var original = DirectSwitch();
        page.Find("[data-testid=resource-related-scope]").Change(fixture.DirectWorkspace.Value);
        Assert.AreSame(original, DirectSwitch(), "Filtering must retain the control's exact scope identity.");
        Switch(page, fixture.DirectWorkspace).Change(true);
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-saved]");
        Assert.AreEqual(fixture.DirectWorkspace, fixture.Writes.Single().ConsumerScopeRef);
    }

    [TestMethod]
    public void SavingUsesReviewedMembershipAndEtagsAndDiscardDoesNotWrite()
    {
        var fixture = new Fixture();
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Switch(page, fixture.Tenant).Change(true);
        page.Find("[data-testid=resource-related-discard]").Click();
        Assert.IsEmpty(fixture.Writes);
        Assert.IsFalse(Switch(page, fixture.Tenant).HasAttribute("checked"));
        Assert.IsEmpty(page.FindAll("[data-testid=resource-related-save]"));
        Switch(page, fixture.Tenant).Change(true);
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-saved]");
        var write = fixture.Writes.Single();
        Assert.AreEqual(fixture.Tenant, write.ConsumerScopeRef);
        Assert.AreEqual(ResourceRelatedAccessMode.Allow, write.Mode);
        Assert.AreEqual("exact-membership", write.MembershipToken);
        Assert.AreEqual("policy-1", write.PolicyETags[fixture.ToolUid]);
        Assert.IsNull(write.ResourceUids);
        Assert.IsEmpty(page.FindAll("[data-testid=resource-related-save]"));
    }

    [TestMethod]
    public void TenantAndWorkspaceChangesAreSavedInOrderWithRefreshedEtags()
    {
        var fixture = new Fixture();
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Switch(page, fixture.Tenant).Change(true);
        Assert.IsTrue(Switch(page, fixture.Workspace).HasAttribute("checked"), "The inherited proposed change must be distinguishable from saved counts.");
        Switch(page, fixture.Workspace).Change(false);
        Assert.IsEmpty(fixture.Writes);
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-saved]");
        Assert.HasCount(2, fixture.Writes);
        Assert.AreEqual(fixture.Tenant, fixture.Writes[0].ConsumerScopeRef);
        Assert.AreEqual(ResourceRelatedAccessMode.Deny, fixture.Writes[1].Mode);
        Assert.AreEqual("policy-2", fixture.Writes[1].PolicyETags[fixture.ToolUid]);
    }

    [TestMethod]
    public void ResourceSelectionIsCapturedWhenTheScopeChangeIsStaged()
    {
        var fixture = new Fixture();
        using var context = Context(fixture);
        var page = Render(context, fixture);
        page.Find(".related-access-details li input").Change(true);
        Switch(page, fixture.Tenant).Change(true);
        page.Find(".related-access-details li input").Change(false);
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-saved]");
        CollectionAssert.AreEqual(new[] { fixture.ToolUid }, fixture.Writes.Single().ResourceUids!.ToArray());
    }

    [TestMethod]
    public void APartialFailureRetainsTheDraftAndRequiresExplicitReviewBeforeRetry()
    {
        var fixture = new Fixture { RejectWrites = true };
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Switch(page, fixture.Tenant).Change(true);
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-review]");
        Assert.IsTrue(page.Find("[data-testid=resource-related-save]").HasAttribute("disabled"));
        Assert.IsEmpty(page.FindAll("[data-testid=resource-related-saved]"));
        Assert.IsTrue(Switch(page, fixture.Tenant).HasAttribute("checked"));
        fixture.Etag = "reviewed-policy";
        fixture.RejectWrites = false;
        page.Find("[data-testid=resource-related-review]").Click();
        page.WaitForAssertion(() => Assert.IsFalse(page.Find("[data-testid=resource-related-save]").HasAttribute("disabled")));
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-saved]");
        Assert.AreEqual("reviewed-policy", fixture.Writes.Last().PolicyETags[fixture.ToolUid]);
    }

    [TestMethod]
    public void ATransportConflictAlsoRetainsPendingChanges()
    {
        var fixture = new Fixture { ThrowOnWrite = true };
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Switch(page, fixture.Tenant).Change(true);
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-review]");
        Assert.IsTrue(Switch(page, fixture.Tenant).HasAttribute("checked"));
        Assert.IsEmpty(page.FindAll("[data-testid=resource-related-saved]"));
        Assert.HasCount(1, page.FindAll("[role=alert]"));
    }

    [TestMethod]
    public async Task ParentRefreshPreservesDraftAndOriginalEtagWhileRevocationDisablesGranting()
    {
        var fixture = new Fixture();
        using var context = Context(fixture);
        var host = context.Render<RevisionHost>(p => p.Add(c => c.Uid, fixture.ParentUid));
        var page = host.FindComponent<ResourceRelatedAccessPanel>();
        Switch(page, fixture.Tenant).Change(true);
        fixture.ParentAllowed = false;
        fixture.Etag = "externally-changed";
        await host.InvokeAsync(host.Instance.Advance);
        page.WaitForAssertion(() => Assert.IsTrue(Switch(page, fixture.Tenant).HasAttribute("disabled")));
        Assert.HasCount(1, page.FindAll("[data-testid=resource-related-save]"));
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForAssertion(() => Assert.HasCount(1, fixture.Writes));
        Assert.AreEqual("policy-1", fixture.Writes.Single().PolicyETags[fixture.ToolUid], "Parent refresh must not silently replace the draft concurrency baseline.");
    }

    [TestMethod]
    public void RestoringInheritanceUsesTheDedicatedModeAndReadOnlyActorsCannotStageWrites()
    {
        var fixture = new Fixture { HasWorkspaceException = true };
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Row(page, fixture.Workspace).QuerySelector("button")!.Click();
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-saved]");
        Assert.AreEqual(ResourceRelatedAccessMode.Inherit, fixture.Writes.Single().Mode);
        fixture.CanManage = false;
        var readOnly = Render(context, fixture);
        Assert.IsTrue(Switch(readOnly, fixture.Tenant).HasAttribute("disabled"));
        Assert.IsEmpty(readOnly.FindAll("[data-testid=resource-related-save]"));
    }

    [TestMethod]
    [DataRow("en-US", "Results: 1 of 3")]
    [DataRow("fr-FR", "Résultats : 1 sur 3")]
    public void InventoryUsesFamilyIconsManagedBadgesAndValidTableCells(string culture, string results)
    {
        using var cultureScope = new TestCultureScope(culture);
        var fixture = new Fixture();
        using var context = Context(fixture);
        var page = context.Render<ResourceRelatedInventoryPanel>(p => p.Add(c => c.ParentUid, fixture.ParentUid));
        page.WaitForElement(".collection-identity");
        var identities = page.FindComponents<CollectionIdentity>();
        CollectionAssert.AreEquivalent(new[] { "wrench", "server", "layers" }, identities.Select(item => item.Instance.IconName).ToArray());
        Assert.IsTrue(identities.All(item => item.Instance.IconBadges is not null));
        var rows = page.FindAll("tbody tr");
        Assert.HasCount(3, rows);
        Assert.IsTrue(rows.All(row => row.Children.Length == 3 && row.Children.All(cell => cell.TagName == "TD")), "Scope and type must be rendered inside the collection's table cells.");
        Assert.AreEqual(fixture.ParentUid.ToString(), page.Find("[data-testid=governed-resource-inventory]").GetAttribute("data-parent-uid"));
        page.Find("input[type=search]").Input("tracking-read");
        page.WaitForAssertion(() => Assert.HasCount(1, page.FindAll("tbody tr")));
        StringAssert.Contains(page.Find("[role=status]").TextContent, results);
    }

    private static AngleSharp.Dom.IElement Row(IRenderedComponent<ResourceRelatedAccessPanel> page, ResourceScopeRef scope) => page.Find($".related-access-row[data-scope-ref='{scope.Value}']");
    private static AngleSharp.Dom.IElement Switch(IRenderedComponent<ResourceRelatedAccessPanel> page, ResourceScopeRef scope) => Row(page, scope).QuerySelector("input[role=switch]")!;
    private static IRenderedComponent<ResourceRelatedAccessPanel> Render(BunitContext context, Fixture fixture)
    {
        var page = context.Render<ResourceRelatedAccessPanel>(p => p.Add(c => c.ParentUid, fixture.ParentUid));
        page.WaitForElement("[data-testid=resource-related-scope]");
        return page;
    }
    private static BunitContext Context(Fixture fixture)
    {
        var context = new BunitContext().WithCollectionPresentation();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        context.Services.AddSingleton<IResourceAccessPolicyClient>(fixture);
        context.Services.AddSingleton<IResourceScopeInventoryClient>(fixture);
        return context;
    }

    private sealed class RevisionHost : ComponentBase
    {
        [Parameter] public Guid Uid { get; set; }
        private int revision;
        public void Advance() { revision++; StateHasChanged(); }
        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenComponent<CascadingValue<int>>(0);
            builder.AddAttribute(1, nameof(CascadingValue<int>.Name), "ResourceAccessRevision");
            builder.AddAttribute(2, nameof(CascadingValue<int>.Value), revision);
            builder.AddAttribute(3, nameof(CascadingValue<int>.ChildContent), (RenderFragment)(content =>
            {
                content.OpenComponent<ResourceRelatedAccessPanel>(0);
                content.AddAttribute(1, nameof(ResourceRelatedAccessPanel.ParentUid), Uid);
                content.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }

    private sealed class Fixture : IResourceAccessPolicyClient, IResourceScopeInventoryClient
    {
        public Guid ParentUid { get; } = Guid.NewGuid();
        public Guid ToolUid { get; } = Guid.NewGuid();
        public Guid ProviderUid { get; } = Guid.NewGuid();
        public Guid SetUid { get; } = Guid.NewGuid();
        public ResourceScopeRef Tenant { get; } = ResourceScopeRef.Tenant(Guid.NewGuid());
        public ResourceScopeRef Workspace { get; } = ResourceScopeRef.Workspace(Guid.NewGuid());
        public ResourceScopeRef OtherTenant { get; } = ResourceScopeRef.Tenant(Guid.NewGuid());
        public ResourceScopeRef DirectWorkspace { get; } = ResourceScopeRef.Workspace(Guid.NewGuid());
        public bool CanManage { get; set; } = true;
        public bool ParentAllowed { get; set; } = true;
        public bool RejectWrites { get; set; }
        public bool ThrowOnWrite { get; set; }
        public bool HasWorkspaceException { get; set; }
        public string Etag { get; set; } = "policy-1";
        public List<ResourceRelatedAccessRequest> Writes { get; } = [];
        public Task<ResourceRelatedAccessSnapshot> GetRelatedAsync(Guid uid, CancellationToken token)
        {
            ResourceAccessIdentity Identity(Guid id, string kind) => new(id, ResourceScopeRef.Instance, ResourceNamespace.Default, kind);
            ResourceAccessPolicyResponse Policy(Guid id, string kind) => new(new(Identity(id, kind), HasWorkspaceException
                ? [new(Workspace, []) { DeniedActions = [ResourceAccessAction.Use], SourceResourceUid = ParentUid }] : []), Etag, DateTimeOffset.UnixEpoch);
            return Task.FromResult(new ResourceRelatedAccessSnapshot(Identity(ParentUid, "ExtensionRegistration"), "exact-membership",
                [new(Identity(ToolUid, "Tool"), "tracking-read", Policy(ToolUid, "Tool")),
                 new(Identity(ProviderUid, "ToolProvider"), "github-provider", Policy(ProviderUid, "ToolProvider")),
                 new(Identity(SetUid, "ToolSet"), "github-read", Policy(SetUid, "ToolSet"))]) { CanManage = CanManage });
        }
        public Task<ResourceRelatedAccessEvaluation> EvaluateRelatedAsync(Guid uid, ResourceScopeRef consumer, CancellationToken token) =>
            Task.FromResult(new ResourceRelatedAccessEvaluation(ParentAllowed && consumer != OtherTenant, 0, 0, 3, HasWorkspaceException && consumer == Workspace ? 1 : 0, []) { Unavailable = 1 });
        public Task<IReadOnlyList<ResourceRelatedAccessResult>> ApplyRelatedAsync(Guid uid, ResourceRelatedAccessRequest request, CancellationToken token)
        {
            Writes.Add(request);
            if (ThrowOnWrite || !ParentAllowed) throw new AgentstrationApiException("Conflict or parent denied", "fixture", HttpStatusCode.Conflict);
            if (!RejectWrites) Etag = $"policy-{Writes.Count + 1}";
            return Task.FromResult<IReadOnlyList<ResourceRelatedAccessResult>>([new(ToolUid, !RejectWrites, RejectWrites ? "policy_conflict" : null)]);
        }
        public Task<ResourceScopeInventoryResponse> GetAsync(CancellationToken cancellationToken) => Task.FromResult(new ResourceScopeInventoryResponse([
            new(ResourceScopeRef.Instance, ResourceScopeKind.Instance, "Instance", null, false, []),
            new(Tenant, ResourceScopeKind.Tenant, "Development", ResourceScopeRef.Instance, false, []),
            new(Workspace, ResourceScopeKind.Workspace, "Default workspace", Tenant, false, []),
            new(OtherTenant, ResourceScopeKind.Tenant, "Services", ResourceScopeRef.Instance, false, []),
            new(DirectWorkspace, ResourceScopeKind.Workspace, "Direct workspace", OtherTenant, false, [])]));
        public Task<IReadOnlyList<ResourceScopeTargetResponse>> GetTargetsAsync(string kind, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceAccessDecision> EvaluateAsync(EvaluateResourceAccessRequest request, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceAccessPolicySnapshot?> GetAsync(Guid resourceUid, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ResourceAccessPolicySnapshot> PutAsync(ResourceAccessPolicy policy, string? etag, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
