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
    [DataRow("en-US", "Tenant or Workspace", "Access to features", "Unsaved changes", "Inherit", "Allow", "Deny", "Availability not reported: 2")]
    [DataRow("fr-FR", "Tenant ou Workspace", "Accès aux fonctionnalités", "Modifications non enregistrées", "Hériter", "Autoriser", "Refuser", "Disponibilité non renseignée : 2")]
    public void ScopePickerAndPendingStateAreLocalizedWithoutWriting(string culture, string picker, string title, string pendingLabel, string inheritLabel, string allowLabel, string denyLabel, string availabilityLabel)
    {
        using var cultureScope = new TestCultureScope(culture);
        var fixture = new Fixture { ToolEnabled = true };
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
        StringAssert.Contains(page.Markup, pendingLabel);
        StringAssert.Contains(Row(page, fixture.Tenant).TextContent, "3/3");
        StringAssert.Contains(Row(page, fixture.Tenant).TextContent, availabilityLabel, "Unknown readiness must be reported independently from authorization.");
        Assert.IsEmpty(fixture.Writes, "Changing a switch must not save or invent effective permission counts.");
        Row(page, fixture.Tenant).QuerySelector("[data-testid=resource-related-expand]")!.Click();
        var unit = page.Find($"select[data-resource-uid='{fixture.ToolUid}']");
        Assert.AreEqual(inheritLabel, unit.QuerySelector("option[value=Inherit]")!.TextContent);
        Assert.AreEqual(allowLabel, unit.QuerySelector("option[value=Allow]")!.TextContent);
        Assert.AreEqual(denyLabel, unit.QuerySelector("option[value=Deny]")!.TextContent);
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
    public void UnitAccessIsEditedInsideItsExpandedScopeAndNeverChangesTheBulkSwitchTarget()
    {
        var fixture = new Fixture();
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Assert.IsEmpty(page.FindAll("[data-testid=resource-related-scope-details]"));
        Row(page, fixture.Workspace).QuerySelector("[data-testid=resource-related-expand]")!.Click();
        var details = page.Find("[data-testid=resource-related-scope-details]");
        StringAssert.Contains(details.TextContent, "Default workspace");
        Assert.IsEmpty(details.QuerySelectorAll("input[type=checkbox]"), "The detail must not contain hidden selection filters.");
        details.QuerySelector($"select[data-resource-uid='{fixture.ToolUid}']")!.Change("Deny");
        Assert.IsEmpty(fixture.Writes);
        Switch(page, fixture.Tenant).Change(true);
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-saved]");
        Assert.IsNull(fixture.Writes[0].ResourceUids);
        Assert.IsTrue(fixture.Writes[1].Individual);
        CollectionAssert.AreEqual(new[] { fixture.ToolUid }, fixture.Writes[1].ResourceUids!.ToArray());
        Assert.AreEqual(fixture.Workspace, fixture.Writes[1].ConsumerScopeRef);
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
        Assert.IsTrue(page.Find("[data-testid=resource-related-save]").HasAttribute("disabled"));
        Assert.IsEmpty(fixture.Writes);
        Assert.AreEqual("policy-1", fixture.Previews.Last().PolicyETags[fixture.ToolUid], "Parent refresh must retain the reviewed draft baseline.");
    }

    [TestMethod]
    public void RestoringInheritanceUsesTheDedicatedModeAndReadOnlyActorsCannotStageWrites()
    {
        var fixture = new Fixture { HasWorkspaceException = true };
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Row(page, fixture.Workspace).QuerySelector("[data-testid=resource-related-expand]")!.Click();
        page.Find($"select[data-resource-uid='{fixture.ToolUid}']").Change("Inherit");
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
        Assert.HasCount(2, rows);
        Assert.IsTrue(rows.All(row => row.Children.Length == 3 && row.Children.All(cell => cell.TagName == "TD")), "Inventory has identity, operational state and activation cells; ownership stays on the icon.");
        Assert.AreEqual(fixture.ParentUid.ToString(), page.Find("[data-testid=governed-resource-inventory]").GetAttribute("data-parent-uid"));
        Assert.HasCount(2, page.FindAll(".metric-card"));
        var header = page.Find(".feature-group > details > summary");
        StringAssert.Contains(header.TextContent, "ToolSet");
        Assert.AreEqual(1, header.QuerySelectorAll(".access-count").Length, "A group has one counter, without a redundant total.");
        Assert.IsNotNull(page.Find(".feature-group-actions .collection-actions-menu"));
        page.Find("input[type=search]").Input("tracking-read");
        page.WaitForAssertion(() => Assert.HasCount(1, page.FindAll("tbody tr")));
        StringAssert.Contains(page.Find("[role=status]").TextContent, results);
    }

    [TestMethod]
    public void PartialPreviewKeepsAResourceDenialAndSeparatesInactiveResourcesFromAuthorization()
    {
        var fixture = new Fixture { Partial = true };
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Switch(page, fixture.Tenant).Change(true);
        StringAssert.Contains(Row(page, fixture.Tenant).TextContent, "2/3");
        StringAssert.Contains(Row(page, fixture.Tenant).TextContent, "1 disabled");
        Row(page, fixture.Tenant).QuerySelector("[data-testid=resource-related-expand]")!.Click();
        StringAssert.Contains(page.Find("[data-testid=resource-related-scope-details]").TextContent, "Disabled");
        Assert.IsEmpty(fixture.Writes);
    }

    [TestMethod]
    public void OwnWritesRefreshOnlyTheirEtagsAndDoNotAcceptAConcurrentUnitPolicyChange()
    {
        var fixture = new Fixture { ConcurrentProviderChange = true };
        using var context = Context(fixture);
        var page = Render(context, fixture);
        Switch(page, fixture.Tenant).Change(true);
        Row(page, fixture.Workspace).QuerySelector("[data-testid=resource-related-expand]")!.Click();
        page.Find($"select[data-resource-uid='{fixture.ProviderUid}']").Change("Deny");
        page.Find("[data-testid=resource-related-save]").Click();
        page.WaitForElement("[data-testid=resource-related-review]");
        Assert.HasCount(2, fixture.Writes);
        Assert.AreEqual("policy-1", fixture.Writes[1].PolicyETags[fixture.ProviderUid], "An unrelated policy changed after the first write and must retain its reviewed ETag.");
        Assert.IsEmpty(page.FindAll("[data-testid=resource-related-saved]"));
    }

    [TestMethod]
    public void PreviewFailureRetainsTheDraftAndRequiresReviewInsteadOfShowingInventedCounts()
    {
        var fixture = new Fixture();
        using var context = Context(fixture);
        var page = Render(context, fixture);
        fixture.PreviewFails = true;
        Switch(page, fixture.Tenant).Change(true);
        page.WaitForElement("[data-testid=resource-related-review]");
        Assert.IsTrue(page.Find("[data-testid=resource-related-save]").HasAttribute("disabled"));
        StringAssert.Contains(Row(page, fixture.Tenant).TextContent, "0/3");
        Assert.IsEmpty(fixture.Writes);
    }

    [TestMethod]
    public void FeatureActivationUsesTheExactOperationalEtagAndDoesNotWriteAccessPolicies()
    {
        var fixture = new Fixture();
        using var context = Context(fixture);
        var changed = 0;
        var access = Render(context, fixture);
        var page = context.Render<ResourceRelatedInventoryPanel>(p => p.Add(c => c.ParentUid, fixture.ParentUid).Add(c => c.FocusUid, fixture.ToolUid)
            .Add(c => c.ActivationChanged, () => { ++changed; access.Render(p => p.Add(c => c.ParentUid, fixture.ParentUid).Add(c => c.OperationalRevision, changed)); }));
        page.WaitForElement("input[role=switch]");
        Assert.AreEqual("tracking-read", page.Find("input[type=search]").GetAttribute("value"));
        page.Find("input[type=search]").Input(string.Empty);
        page.Find("input[role=switch]").Change(true);
        page.WaitForAssertion(() => Assert.HasCount(1, fixture.Activations));
        var request = fixture.Activations.Single();
        page.WaitForAssertion(() => Assert.AreEqual(1, changed));
        Assert.IsTrue(request.Enabled);
        Assert.AreEqual("activation-1", request.OperationalETags[fixture.ToolUid]);
        CollectionAssert.AreEqual(new[] { fixture.ToolUid }, request.ResourceUids.ToArray());
        Assert.IsEmpty(fixture.Writes);
        Assert.AreEqual(string.Empty, page.Find("input[type=search]").GetAttribute("value"), "A refresh after activation must not reset a filter the user cleared.");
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
        public bool Partial { get; set; }
        public bool PreviewFails { get; set; }
        public bool ConcurrentProviderChange { get; set; }
        public bool ToolEnabled { get; set; }
        public List<ResourceRelatedAccessPreviewRequest> Previews { get; } = [];
        public List<ResourceRelatedActivationRequest> Activations { get; } = [];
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
                ? [new(Workspace, []) { DeniedActions = [ResourceAccessAction.Use], SourceResourceUid = ParentUid }] : []), id == ProviderUid && ConcurrentProviderChange && Writes.Count > 0 ? "concurrent-policy" : Etag, DateTimeOffset.UnixEpoch);
            return Task.FromResult(new ResourceRelatedAccessSnapshot(Identity(ParentUid, "ExtensionRegistration"), "exact-membership",
                [new(Identity(ToolUid, "Tool"), "tracking-read", Policy(ToolUid, "Tool")) { CanActivate = true, Enabled = ToolEnabled, Available = true, OperationalETag = "activation-1" },
                 new(Identity(ProviderUid, "ToolProvider"), "github-provider", Policy(ProviderUid, "ToolProvider")),
                 new(Identity(SetUid, "ToolSet"), "github-read", Policy(SetUid, "ToolSet")) { MemberUids = [ToolUid] }]) { CanManage = CanManage });
        }
        public Task<ResourceRelatedAccessPreview> PreviewRelatedAsync(Guid uid, ResourceRelatedAccessPreviewRequest request, CancellationToken token)
        {
            Previews.Add(request);
            if (PreviewFails) throw new AgentstrationApiException("Preview conflict", "fixture", HttpStatusCode.Conflict);
            var proposed = Writes.Select(write => new ResourceRelatedAccessChange(write.ConsumerScopeRef, write.Mode, write.ResourceUids, write.Individual)).Concat(request.Changes).ToArray();
            var scopes = request.ConsumerScopes.Select(scope =>
            {
                var eligible = ParentAllowed && scope != OtherTenant;
                var items = new[] { ToolUid, ProviderUid, SetUid }.Select(resource =>
                {
                    var direct = proposed.LastOrDefault(change => change.ConsumerScopeRef == scope && (change.ResourceUids is null || change.ResourceUids.Contains(resource)));
                    var inherited = scope == Workspace ? proposed.LastOrDefault(change => change.ConsumerScopeRef == Tenant && (change.ResourceUids is null || change.ResourceUids.Contains(resource))) : null;
                    var mode = direct?.Mode == ResourceRelatedAccessMode.Inherit ? inherited?.Mode : direct?.Mode ?? inherited?.Mode;
                    var allow = eligible && mode == ResourceRelatedAccessMode.Allow && !(Partial && resource == ProviderUid);
                    return new ResourceRelatedAccessResourceEvaluation(resource, allow, allow, allow ? "propagated_grant" : "explicit_deny", direct?.Mode,
                        resource == ToolUid && !ToolEnabled, false) { HasExplicitRule = direct is not null || HasWorkspaceException && scope == Workspace };
                }).ToArray();
                return new ResourceRelatedAccessScopePreview(scope, new(eligible, items.Count(item => item.Authorized), items.Count(item => item.Authorized), 3, 0, []), items);
            }).ToArray();
            return Task.FromResult(new ResourceRelatedAccessPreview(scopes, []));
        }
        public Task<IReadOnlyList<ResourceRelatedAccessResult>> ActivateRelatedAsync(Guid uid, ResourceRelatedActivationRequest request, CancellationToken token)
        {
            Activations.Add(request); ToolEnabled = request.Enabled;
            return Task.FromResult<IReadOnlyList<ResourceRelatedAccessResult>>([new(ToolUid, true, null)]);
        }
        public Task<ResourceRelatedAccessEvaluation> EvaluateRelatedAsync(Guid uid, ResourceScopeRef consumer, CancellationToken token) =>
            Task.FromResult(new ResourceRelatedAccessEvaluation(ParentAllowed && consumer != OtherTenant, 0, 0, 3, HasWorkspaceException && consumer == Workspace ? 1 : 0, []) { Unavailable = 1 });
        public Task<IReadOnlyList<ResourceRelatedAccessResult>> ApplyRelatedAsync(Guid uid, ResourceRelatedAccessRequest request, CancellationToken token)
        {
            Writes.Add(request);
            if (ThrowOnWrite || !ParentAllowed) throw new AgentstrationApiException("Conflict or parent denied", "fixture", HttpStatusCode.Conflict);
            if (ConcurrentProviderChange && request.Individual && request.ResourceUids?.Contains(ProviderUid) == true
                && request.PolicyETags[ProviderUid] != "concurrent-policy")
                return Task.FromResult<IReadOnlyList<ResourceRelatedAccessResult>>([new(ProviderUid, false, "policy_conflict")]);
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
