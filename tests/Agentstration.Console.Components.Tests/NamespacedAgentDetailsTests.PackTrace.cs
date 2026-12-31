using System.Net;
using Agentstration.Identity.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

public sealed partial class NamespacedAgentDetailsTests
{
    private static readonly PackIdentity TracePack = new("agentstration", "daily-life-assistant");
    private static readonly Guid InstallationUid = Guid.Parse("36dda53a-db6a-4f69-be22-d495f38ac527");
    private static readonly Guid ProfileUid = Guid.Parse("ba8e0622-4c54-4ed8-bdce-87a47a1d6e30");
    private static readonly PackDeploymentRelease TraceRelease = new("2.0.0", new string('a', 64));

    [TestMethod]
    [DataRow("en-US", "Pack provenance")]
    [DataRow("fr-FR", "Provenance du Pack")]
    public async Task ManagedIdentityOpensOnlyTheRecordedDeploymentAndRetainedArchive(string locale, string heading)
    {
        using var culture = new CultureScope(locale);
        using var context = ManagedContext(out var agents, TraceContext(FakeManagementClient.Scope, platformAdmin: true));
        var packs = await ConfigureNativeTraceAsync(context, agents);
        const string catalogueContext = "/packs/available?publisher=agentstration&packName=daily-life-assistant&version=2.0.0";
        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(navigation.GetUriWithQueryParameter("returnUrl", catalogueContext));
        ConfigureNavigation(context);
        var cut = context.Render<NamespacedAgentDetails>(p => p.Add(c => c.AgentNamespace, FakeManagementClient.PackNamespace.Value)
            .Add(c => c.Name, "concierge"));
        await ManagedSectionAsync(cut, "definition/identity");

        var panel = cut.Find("[data-testid=agent-pack-provenance]");
        Assert.Contains(heading, panel.TextContent);
        Assert.Contains("service 3.0.0", panel.TextContent);
        Assert.AreEqual((FakeManagementClient.Scope, TracePack, ProfileUid), packs.InventoryAddress!.Value);
        Assert.AreEqual(0, packs.LegacyReads);
        var deployment = panel.QuerySelector("[data-testid=agent-pack-deployment]")!.GetAttribute("href")!;
        Assert.StartsWith($"/packs/deployments/{TracePack.Publisher}/{TracePack.Name}/{ProfileUid:D}?", deployment);
        Assert.Contains(Uri.EscapeDataString(FakeManagementClient.Scope.Value), deployment);
        var catalogue = panel.QuerySelector("[data-testid=agent-pack-catalogue]")!.GetAttribute("href")!;
        var query = QueryHelpers.ParseQuery(catalogue.Split('?')[1]);
        Assert.AreEqual($"sha256:{TraceRelease.ArchiveSha256}", query["archiveDigest"].ToString());
        Assert.AreEqual(TraceRelease.Version, query["version"].ToString());
        Assert.Contains(Uri.EscapeDataString(catalogueContext), query["returnUrl"].ToString());
        Assert.AreEqual(catalogueContext, cut.Find("[data-testid=namespaced-agent-context-return]").GetAttribute("href"));
        Assert.IsTrue(cut.FindComponent<ResourceDefinitionForm>().Instance.ReadOnly);
    }

    [TestMethod]
    [DataRow("borrowed")]
    [DataRow("other-uid")]
    [DataRow("forbidden")]
    [DataRow("different-workspace")]
    public async Task IdentityDoesNotLinkAnUnverifiedOrUnauthorizedDeployment(string condition)
    {
        using var context = ManagedContext(out var agents, TraceContext(condition == "different-workspace"
            ? ResourceScopeRef.Workspace(Guid.Parse("f9294556-e2ed-4678-8411-e7edfe6816a3")) : FakeManagementClient.Scope,
            platformAdmin: true, canWrite: condition == "different-workspace"));
        var packs = await ConfigureNativeTraceAsync(context, agents);
        var inventory = packs.Inventory!;
        if (condition == "borrowed")
            packs.Inventory = inventory with { ManagedInventory = [], BorrowedReferences = inventory.ManagedInventory };
        if (condition == "other-uid")
            packs.Inventory = inventory with { ManagedInventory = [inventory.ManagedInventory.Single() with { Uid = ProfileUid }] };
        if (condition == "forbidden")
            packs.InventoryError = new AgentstrationApiException("Forbidden", "fixture", HttpStatusCode.Forbidden);
        var cut = RenderManaged(context);
        await ManagedSectionAsync(cut, "definition/identity");
        Assert.IsNotNull(cut.Find("[data-testid=agent-pack-provenance]"));
        Assert.IsEmpty(cut.FindAll("[data-testid=agent-pack-deployment], [data-testid=agent-pack-catalogue]"));
        Assert.IsEmpty(cut.FindAll("[data-testid=switch-to-owner-context]"));
        Assert.AreEqual(condition == "different-workspace" ? 0 : 1, packs.InventoryReads);
        Assert.AreEqual(0, packs.CatalogueReads);
        await ManagedSectionAsync(cut, "definition/runtime");
        Assert.IsEmpty(cut.FindAll(".resource-section-actions button"));
    }

    [TestMethod]
    public async Task WorkspaceReaderCanFollowTheDeploymentWithoutAccessToTheRetainedCatalogue()
    {
        using var context = ManagedContext(out var agents, TraceContext(FakeManagementClient.Scope));
        var packs = await ConfigureNativeTraceAsync(context, agents);
        var cut = RenderManaged(context);
        await ManagedSectionAsync(cut, "definition/identity");
        Assert.IsNotNull(cut.Find("[data-testid=agent-pack-deployment]"));
        Assert.IsEmpty(cut.FindAll("[data-testid=agent-pack-catalogue]"));
        Assert.AreEqual(0, packs.CatalogueReads);
    }

    [TestMethod]
    public async Task IdentityPresentsTheLogicalScopeOfAnAdministrativeWorkspace()
    {
        var tenant = ResourceScopeRef.Tenant(Guid.Parse("cd6ae55b-789d-46c9-8961-01699710dc23"));
        using var context = ManagedContext(out var agents, TraceContext(tenant, operatingWorkspace: FakeManagementClient.Scope.TargetId));
        var packs = await ConfigureNativeTraceAsync(context, agents);
        var cut = RenderManaged(context);
        await ManagedSectionAsync(cut, "definition/identity");
        Assert.AreEqual(tenant, cut.FindComponent<ConsoleResourceDetailsTemplate>().Instance.PresentationScopeRef);
        Assert.AreEqual(tenant, cut.FindComponent<ResourceIdentityEditor>().Instance.PresentationScopeRef);
        Assert.IsEmpty(cut.FindAll("[data-testid=agent-pack-deployment]"));
        Assert.IsEmpty(cut.FindAll("[data-testid=switch-to-owner-context]"));
        Assert.AreEqual(0, packs.InventoryReads);
    }

    private static async Task<FakePacksClient> ConfigureNativeTraceAsync(BunitContext context, FakeManagementClient agents)
    {
        var saved = (await agents.GetAgentAsync(FakeManagementClient.PackNamespace, "concierge", CancellationToken.None)).Value;
        var owner = FakeManagementClient.Scope;
        agents.Replacement = saved with
        {
            Governance = ResourceGovernance.Pack($"{owner.Value}/PackDeployment/{InstallationUid:N}/{ProfileUid:N}", TracePack.ToString(), TraceRelease.Version)
                with
            { AppliedBy = new("profile-revision", "service", "3.0.0", Guid.NewGuid(), owner, "pack/service/agent.yaml") }
        };
        var row = new PackDeploymentInventoryRow(InstallationUid, TracePack, owner, new(ProfileUid, "service"), TraceRelease, null);
        var packs = (FakePacksClient)context.Services.GetRequiredService<IPacksClient>();
        packs.Inventory = new(row, [new(owner, saved.Namespace, saved.Kind, saved.Name, saved.Uid, saved.Generation, null)], [], []);
        packs.Retained = new([new(new(TracePack, TraceRelease.Version, $"sha256:{TraceRelease.ArchiveSha256}"), [])], null);
        return packs;
    }

    private static IConsoleContextProvider TraceContext(ResourceScopeRef selected, bool platformAdmin = false, bool canWrite = false,
        Guid? operatingWorkspace = null)
    {
        var workspace = operatingWorkspace ?? (selected.Kind == ResourceScopeKind.Workspace ? selected.TargetId.GetValueOrDefault() : Guid.Empty);
        HashSet<string> permissions = [AuthorizationPermissions.ResourcesRead];
        if (canWrite) permissions.Add(AuthorizationPermissions.ResourcesWrite);
        var kind = selected.Kind == ResourceScopeKind.Workspace ? ConsoleContextKind.Workspace : ConsoleContextKind.Tenant;
        ConsoleContextOption[] options = platformAdmin ? [new("/instance", ConsoleContextKind.Instance, null, null, null, null, null, "Instance")] : [];
        return new TraceContextProvider(new(Guid.NewGuid(), "Fixture", selected.Value, kind, Guid.Empty, "sample", "Sample",
            workspace, "internal", "Internal Workspace", permissions, [], options));
    }

    private sealed class TraceContextProvider(ConsoleContextSnapshot current) : IConsoleContextProvider
    {
        public Task<ConsoleContextSnapshot> GetAsync(CancellationToken cancellationToken) => Task.FromResult(current);
    }
}
