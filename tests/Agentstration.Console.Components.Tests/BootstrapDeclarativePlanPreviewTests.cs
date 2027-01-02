using Agentstration.Bootstrap.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.Bootstrap;
using Bunit;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Tests;

[TestClass]
[DoNotParallelize]
public sealed class BootstrapDeclarativePlanPreviewTests
{
    [TestMethod]
    [DataRow("en-US", "Planned Workspace", "Bounded deferred check", "Blocks approval", "Retain existing resource", "Active variant", "remote extension")]
    [DataRow("fr-FR", "Espace de travail prévu", "Vérification différée et bornée", "Bloque l’approbation", "Conserver la ressource existante", "Variante active", "extension distante")]
    public void RendersExactOrderedLocalAndAepEvidenceWithLocalizedDecisions(
        string culture, string planned, string deferred, string blocked, string retain, string active, string remote)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (plan, longId) = BuildPlan();
        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));
        var contents = cut.Find("[data-testid=bootstrap-declarative-plan]").TextContent;
        Assert.Contains(planned, contents);
        Assert.Contains(deferred, contents);
        Assert.Contains(blocked, contents);
        Assert.Contains(active, contents);
        Assert.Contains(remote, contents);
        Assert.Contains("nantes-foundry", contents);
        Assert.Contains(ResourceScopeRef.Tenant(plan.Target.PlannedWorkspace!.TenantId).Value, contents);
        Assert.Contains(plan.Fingerprint, contents);
        Assert.Contains(longId, contents);
        Assert.Contains("local-catalogue", contents);
        Assert.Contains("stable-foundry", contents);
        Assert.Contains("provider-with-an-exact-published-origin", contents);
        Assert.Contains("managed-existing-endpoint", contents);
        Assert.Contains("etag-retained", contents);
        Assert.Contains("future-nantes", contents);

        var actions = cut.FindAll("[data-testid=bootstrap-plan-action]");
        Assert.HasCount(3, actions);
        Assert.Contains(retain, actions[1].QuerySelector("summary")!.TextContent);
        Assert.Contains(longId, actions[2].TextContent);
        Assert.HasCount(3, cut.FindAll(".plan-actions details > summary"));
        Assert.HasCount(1, cut.FindAll("button[type=button]"));
        Assert.IsEmpty(cut.FindAll("a[href], form"));
    }

    [TestMethod]
    public void DisplaysExistingWorkspaceWithoutInventingASymbolicDestinationOrRemoteOrigin()
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (previous, _) = BuildPlan();
        var workspace = ResourceScopeRef.Workspace(Guid.Parse("850263f4-4cc9-40ad-a603-3ece1a779930"));
        var plan = previous with
        {
            Target = new(BootstrapProfileScope.Workspace, workspace, null),
            Variant = null,
            Profiles = [previous.Profiles[0]],
            Actions = [previous.Actions[1] with { Owner = workspace }],
            Issues = []
        };
        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));
        var all = cut.Find("[data-testid=bootstrap-declarative-plan]").TextContent;
        Assert.Contains(workspace.Value, all);
        Assert.DoesNotContain("Planned Workspace", all);
        Assert.DoesNotContain("remote extension", all);
        Assert.IsEmpty(cut.FindAll("[role=alert]"));
    }

    [TestMethod]
    public void PreservesThePlanOrderAndUsesTheCurrentFingerprintAcrossCatalogueOrigins()
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (plan, _) = BuildPlan();
        var publication = plan.Actions[2].UnboundPublication!;
        var local = plan with { Profiles = [plan.Profiles[0]] };
        var remote = plan with
        {
            Fingerprint = "sha256:" + new string('9', 64),
            Profiles = [plan.Profiles[1]],
            Actions = [plan.Actions[0], plan.Actions[1], plan.Actions[2] with
            {
                UnboundPublication = publication with
                {
                    Pin = publication.Pin! with { LocalInstallationUid = null, Aep = plan.Profiles[1].Aep!.Pin.Catalogue }
                }
            }]
        };
        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, local));
        var ordered = cut.FindAll(".plan-actions summary code").Select(node => node.TextContent).ToArray();
        Assert.Contains(local.Fingerprint, cut.Find(".plan-fingerprint").TextContent);
        Assert.IsEmpty(cut.FindAll("p[role=status]"));

        cut.Render(parameters => parameters.Add(value => value.Plan, remote));
        CollectionAssert.AreEqual(ordered, cut.FindAll(".plan-actions summary code").Select(node => node.TextContent).ToArray());
        Assert.Contains(remote.Fingerprint, cut.Find(".plan-fingerprint").TextContent);
        Assert.DoesNotContain(local.Fingerprint, cut.Find(".plan-fingerprint").TextContent);
        Assert.Contains("remote extension", cut.Find("p[role=status]").TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "Withdraw from discovery", "Historical publication", "search limit")]
    [DataRow("fr-FR", "Retirer de la découverte", "Publication historique", "limite de recherche")]
    public void RendersExactUnlistVersionAndBoundedImpact(string culture, string label, string assessment, string limit)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (previous, _) = BuildPlan();
        var resource = new ResourceAddress(ResourceNamespace.Default, "Flow", "published-flow");
        var revision = previous.Actions[1].ExpectedRevision!;
        var target = new ResourceLifecycleTarget(revision.Uid,
            new(ResourceScopeRef.Instance, resource.Namespace, resource.Kind, resource.Name), revision.Version);
        var approval = new BootstrapUnlistApproval(target, "lifecycle-etag", "state-digest",
            new("exact-publication", "graph-digest", [new(["exact-publication", "pinned-consumer"], "historical-publication")],
                Truncated: true, HasCycles: false, GloballyComplete: false, Limitations: []));
        var action = new BootstrapDeclarativePlanAction("unlist", BootstrapDeclarativeActionKind.Unlist, resource,
            ResourceScopeRef.Instance, null, revision, ResourceGovernance.User, [], ["selected"])
        { Unlist = approval };
        var plan = previous with { Actions = [action], Issues = [], Profiles = [] };

        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));

        Assert.Contains(label, cut.Find(".plan-actions summary").TextContent);
        Assert.Contains("1.2.3", cut.Find(".plan-actions").TextContent);
        Assert.Contains(limit, cut.Find(".plan-actions").TextContent);
        var path = cut.Find(".plan-impact-paths li").TextContent;
        Assert.Contains(assessment, path);
        Assert.Contains("exact-publication → pinned-consumer", path);
    }

    [TestMethod]
    [DataRow("en-US", "Delete permanently", "permanently deletes", "Tools in the category are preserved.")]
    [DataRow("fr-FR", "Supprimer définitivement", "supprime définitivement", "Les outils de la catégorie sont conservés.")]
    public void RendersExactDeletionAndItsObservedImpact(string culture, string label, string effect, string impactBasis)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (previous, _) = BuildPlan();
        var workspace = ResourceScopeRef.Workspace(Guid.NewGuid());
        var target = new ResourceLifecycleTarget(Guid.NewGuid(), new(workspace, ResourceNamespace.Default, "ToolCategory", "archive"));
        var revision = previous.Actions[1].ExpectedRevision! with { Uid = target.Uid, Version = null };
        var action = new BootstrapDeclarativePlanAction("delete-category", BootstrapDeclarativeActionKind.Delete, target.Address.Address,
            workspace, null, revision, ResourceGovernance.User, [], ["selected"])
        {
            Delete = new(target, "tool-category-presentation-only",
                new("category", "graph-digest", [new(["category", "observed-reference"], "recorded-dependency-review")], false, false, false, []))
        };
        var plan = previous with { Actions = [action], Issues = [new("bootstrap_delete_in_use", action.Id)], Profiles = [] };

        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));

        Assert.Contains(label, cut.Find(".plan-actions summary").TextContent);
        Assert.AreEqual($"{label} (1)", cut.Find("[data-testid='bootstrap-plan-action-summary']").TextContent);
        var contents = cut.Find(".plan-actions").TextContent;
        Assert.Contains(effect, contents);
        Assert.Contains(impactBasis, contents);
        Assert.Contains(workspace.Value, contents);
        Assert.Contains(target.Uid.ToString("D"), contents);
        Assert.Contains("category → observed-reference", cut.Find(".plan-impact-paths li").TextContent);
        Assert.HasCount(1, cut.FindAll(".plan-issues li[role=alert]"));
    }

    [TestMethod]
    [DataRow("en-US", "Incompatible", "Publications retaining the current schema")]
    [DataRow("fr-FR", "Incompatible", "Publications qui conservent le schéma actuel")]
    public void RendersSchemaMigrationCompatibilityAndPinnedPublications(string culture, string compatibility, string pinnedLabel)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (previous, _) = BuildPlan();
        var owner = ResourceScopeRef.Instance;
        var publication = new ResourceLifecycleTarget(Guid.NewGuid(), new(owner, ResourceNamespace.Default, "SchemaVersion", "atlas-v1"), "1.0.0");
        var successor = publication.Address with { Name = "atlas-next-v2" };
        var consumer = new ResourceLifecycleTarget(Guid.NewGuid(), new(owner, ResourceNamespace.Default, "DataSource", "airport-feed"));
        var migration = new BootstrapSchemaMigrationPreview(new(publication, consumer), BootstrapSchemaMigrationStatus.Incompatible,
            successor, "2.0.0", "successor-hash", null, null, null, [new(["atlas-v1", "exact-query-publication"], "historical-publication")]);
        var action = new BootstrapDeclarativePlanAction("withdraw-atlas", BootstrapDeclarativeActionKind.Unlist, publication.Address.Address,
            owner, null, null, ResourceGovernance.User, [], ["replacement"])
        {
            Unlist = new(publication, "lifecycle-etag", "state-digest", new("atlas-v1", "graph-digest", [], false, false, false, []))
            { SchemaMigration = migration }
        };
        var plan = previous with { Actions = [action], Issues = [], Profiles = [] };

        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));

        var contents = cut.Find(".plan-actions").TextContent;
        Assert.Contains(compatibility, contents);
        Assert.Contains("1.0.0", contents);
        Assert.Contains("2.0.0", contents);
        Assert.Contains("airport-feed", contents);
        Assert.Contains(consumer.Uid.ToString("D"), contents);
        Assert.AreEqual(pinnedLabel, cut.Find(".plan-actions h5").TextContent);
        Assert.Contains("atlas-v1 → exact-query-publication", cut.Find(".plan-impact-paths li").TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "Planned successor", "after confirming creation")]
    [DataRow("fr-FR", "Successeur prévu", "après confirmation de la création")]
    public void RendersTheSuccessorAndOrderOfAReplacementPlan(string culture, string label, string reason)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (previous, _) = BuildPlan();
        var owner = ResourceScopeRef.Instance;
        var successor = new ScopedResourceAddress(owner, ResourceNamespace.Default, "Schema", "atlas-next");
        var predecessor = successor with { Name = "atlas" };
        var revision = previous.Actions[1].ExpectedRevision! with { Version = null };
        var target = new ResourceLifecycleTarget(revision.Uid, predecessor);
        var create = new BootstrapDeclarativePlanAction("create-atlas-next", BootstrapDeclarativeActionKind.Create, successor.Address,
            owner, new(successor, "content-digest"), null, ResourceGovernance.User, [], ["selected"]);
        var withdraw = new BootstrapDeclarativePlanAction("withdraw-atlas", BootstrapDeclarativeActionKind.Unlist, predecessor.Address,
            owner, null, revision, ResourceGovernance.User, [create.Id], ["replacement"])
        {
            Unlist = new(target, "lifecycle-etag", "state-digest", new("predecessor", "graph-digest", [], false, false, false, []))
            { SuccessorActionId = create.Id }
        };
        var plan = previous with { Actions = [create, withdraw], Issues = [], Profiles = [] };

        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));

        var actions = cut.FindAll(".plan-actions > li");
        Assert.HasCount(2, actions);
        Assert.AreEqual(successor.Address.ToString(), actions[0].QuerySelector("summary code")!.TextContent);
        Assert.AreEqual(predecessor.Address.ToString(), actions[1].QuerySelector("summary code")!.TextContent);
        Assert.Contains(label, actions[1].TextContent);
        Assert.Contains(successor.ToString(), actions[1].TextContent);
        Assert.Contains(reason, actions[1].TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "Current archive", "Proposed archive", "Retained active profile")]
    [DataRow("fr-FR", "Archive actuelle", "Archive proposée", "Profil actif conservé")]
    public void RendersBothArchivesAndTheRetainedProfilesInAnUpgrade(string culture, string current, string proposed, string retained)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (previous, _) = BuildPlan();
        var oldArchive = new PackArchivePin(new("fixture", "atlas"), "1.0.0", "sha256:old");
        var newArchive = oldArchive with { Version = "2.0.0", ArchiveDigest = "sha256:new" };
        var deploymentUid = Guid.NewGuid();
        var retainedUid = Guid.NewGuid();
        var plan = previous with
        {
            Profiles = [],
            Actions = [],
            Issues = [],
            PackDeployments = [new(newArchive, null, ["schema"], deploymentUid, "deployment-etag")
                { Upgrade = new(oldArchive, Guid.NewGuid(), [new(retainedUid, "schema")]) }]
        };

        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));

        var upgrade = cut.Find(".plan-pack-upgrades");
        var facts = upgrade.QuerySelectorAll("dt, dd").Select(item => item.TextContent.Trim()).ToArray();
        Assert.AreEqual(current, facts[0]);
        Assert.Contains("1.0.0 · sha256:old", facts[1]);
        Assert.AreEqual(proposed, facts[2]);
        Assert.Contains("2.0.0 · sha256:new", facts[3]);
        Assert.AreEqual(deploymentUid.ToString("D"), facts[5]);
        Assert.AreEqual(retained, facts[6]);
        Assert.AreEqual($"schema · {retainedUid:D}", facts[7]);
    }

    [TestMethod]
    [DataRow("en-US", "Current variant", "Requested variant", "No variant", "requires a reconfiguration")]
    [DataRow("fr-FR", "Variante actuelle", "Variante demandée", "Aucune variante", "exige une reconfiguration")]
    public void RendersTheRecordedAndRequestedVariantsForABlockedPackChange(
        string culture, string current, string requested, string noVariant, string requiresReconfiguration)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (original, _) = BuildPlan();
        var archive = new PackArchivePin(new("fixture", "pack"), "1.0.0", "sha256:pack");
        var deployment = new BootstrapApprovedPackDeployment(archive, null, ["schema"], Guid.NewGuid(), "pack-etag")
        {
            VariantComparison = new(Guid.NewGuid(), "local", null)
        };
        var unchanged = deployment with { VariantComparison = new(Guid.NewGuid(), null, null) };
        var plan = original with
        {
            Actions = [],
            Profiles = [],
            Issues = [new("pack_deployment_variant_reconfiguration_required")],
            PackDeployments = [unchanged, deployment]
        };

        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));

        var section = cut.Find(".plan-pack-variant-changes");
        var facts = section.QuerySelectorAll("dt, dd").Select(item => item.TextContent.Trim()).ToArray();
        CollectionAssert.AreEqual(new[] { current, "local", requested, noVariant }, facts[2..]);
        Assert.Contains("fixture/pack@1.0.0", facts[1]);
        Assert.Contains(requiresReconfiguration, cut.Find(".plan-issues").TextContent);
    }

    [TestMethod]
    [DataRow("en-US", "Remote processing", "Role compatibility unverified", "Update required after publication")]
    [DataRow("fr-FR", "Traitement distant", "Compatibilité avec le rôle non vérifiée", "Mise à jour nécessaire après publication")]
    public void RendersResolvedPackModelsAndAffectedRevisions(string culture, string processing, string support, string referenceUpdate)
    {
        using var locale = new TestCultureScope(culture);
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (original, _) = BuildPlan();
        var archive = new PackArchivePin(new("fixture", "pack"), "1.0.0", "sha256:pack");
        var flow = new ScopedResourceAddress(ResourceScopeRef.Workspace(Guid.NewGuid()), archive.Identity.Namespace, "Flow", "pack-classifier");
        var current = new BootstrapCompositionDependencyRevision(Guid.NewGuid(), null, "flow-etag", "1.0.0");
        var binding = new BootstrapPackVariantModelBinding(new("classifier"), null, "model-config", null, null, "Json");
        var model = new BootstrapPackVariantResolvedModel("remote-model", "Json", "Ready", "remote", "Supported", "Unknown", false,
            "contribution", true, null, null, null, null);
        var deployment = new BootstrapApprovedPackDeployment(archive, "cloud", ["schema"], Guid.NewGuid(), "pack-etag")
        {
            VariantComparison = new(Guid.NewGuid(), "local", "cloud")
            {
                ModelChanges = [new("schema", BootstrapModelRole.JsonClassification, binding, binding) { RequestedModel = model }],
                AffectedConsumers = [new(flow, current, new(flow, current), [])
                { ProposedPublicationVersion = "1.0.1", RequiresReferenceUpdate = true }]
            }
        };
        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan,
            original with { Actions = [], Profiles = [], PackDeployments = [deployment] }));

        var section = cut.Find(".plan-pack-variant-changes").TextContent;
        foreach (var fact in new[] { "remote-model", processing, support, "pack-classifier", "1.0.1", referenceUpdate })
            Assert.Contains(fact, section);
    }

    [TestMethod]
    public void RendersTheStoreActivationContractForApproval()
    {
        using var locale = new TestCultureScope("en-US");
        using var context = new BunitContext();
        context.Services.AddLocalization(options => options.ResourcesPath = "Resources");
        var (previous, _) = BuildPlan();
        var owner = ResourceScopeRef.Instance;
        var tool = new ResourceAddress(ResourceNamespace.Default, "Tool", "reflect");
        var profile = new ScopedResourceAddress(owner, ResourceNamespace.Default, "StoreProfileVersion", "memory");
        var installation = new ScopedResourceAddress(owner, ResourceNamespace.Default, "ExtensionRegistration", "provider");
        var revision = previous.Actions[1].ExpectedRevision!;
        var action = new BootstrapDeclarativePlanAction("activate", BootstrapDeclarativeActionKind.Update, tool,
            owner, null, revision, null, [], ["selected"])
        {
            StoreToolActivation = new(new(profile, Guid.NewGuid(), "sha256:profile", "reflect", "memory-reflect", "1.2.0"),
                installation, Guid.NewGuid(), 1, revision, "sha256:mapping")
        };
        var plan = previous with { Actions = [action], Issues = [], Profiles = [] };

        var cut = context.Render<BootstrapDeclarativePlanPreview>(parameters => parameters.Add(value => value.Plan, plan));

        var row = cut.Find(".plan-actions > li").TextContent;
        Assert.Contains("Update", row);
        Assert.Contains(profile.ToString(), row);
        Assert.Contains("sha256:profile", row);
        Assert.Contains("memory-reflect@1.2.0", row);
        Assert.Contains(installation.ToString(), row);
        Assert.Contains("sha256:mapping", row);
        Assert.Contains("operations", cut.Find(".plan-facts + [role='status']").TextContent);
    }

    private static (BootstrapDeclarativePlan Plan, string LongId) BuildPlan()
    {
        var tenant = Guid.Parse("d24e129f-993f-45ad-8456-ddaa2ddab77d");
        var revision = new BootstrapAepResourceRevision(Guid.Parse("89aba14d-9610-4524-957c-d9a60ea75f27"), 2, "etag-aep");
        var registration = new BootstrapAepInstallationPin("provider-with-an-exact-published-origin", "2.0.0",
            Guid.Parse("4ba82a40-2632-4c22-9f2d-edc41a795d84"), revision, revision with { Generation = 3 });
        var aep = new BootstrapAepCataloguePin(registration, "stable-foundry", "1.0.0", "sha256:" + new string('b', 64));
        var catalogue = new ResourceCatalogReference(new("local", "local-catalogue"),
            new("Parameter", ResourceNamespace.Default, "configuration", "1.0.0"));
        var pin = new BootstrapCatalogUnitPin(catalogue, "sha256:" + new string('c', 64), "sha256:" + new string('d', 64),
            "sha256:" + new string('e', 64), LocalInstallationUid: Guid.Parse("048dbff8-75df-49fd-bec9-65fb564224d4"));
        var address = new ResourceAddress(ResourceNamespace.Default, "Parameter", "configuration");
        var existing = new ResourceAddress(ResourceNamespace.Default, "ConnectedService", "managed-existing-endpoint");
        var longId = ResourceScopeRef.Instance.Value + "/default/ConnectedService/" + new string('q', 260);
        var planned = new BootstrapProspectiveWorkspace(tenant, "future-nantes", "Nantes");
        var actions = new BootstrapDeclarativePlanAction[]
        {
            new("workspace:create", BootstrapDeclarativeActionKind.CreateWorkspace, null, ResourceScopeRef.Tenant(tenant),
                null, null, ResourceGovernance.User, [], ["target"]),
            new(longId, BootstrapDeclarativeActionKind.Retain, existing, ResourceScopeRef.Instance, null,
                new(Guid.Parse("474151da-492a-4115-84c0-04e6ee6dfd77"), 4, "etag-retained", "1.2.3"),
                ResourceGovernance.Extension("exact-managed-endpoint", "foundry", "2.0.0"), [], ["dependency"]),
            new("workspace:resource:default:Parameter:configuration", BootstrapDeclarativeActionKind.Create, address,
                null, null, null, null, ["workspace:create", longId], ["selected", "profile:local-profile", longId], Deferred: true)
            {
                UnboundPublication = new(pin.ContentDigest, pin, null, null, ResourceManifestManagementIntent.Editable)
            }
        };
        return (new("agentstration-bootstrap-application-plan-v1", "sha256:" + new string('a', 64),
            Guid.Parse("f88cd418-e0c6-4797-a7fe-08c168226aea"), BootstrapDeclarativeSelectionMode.Explicit,
            new(BootstrapProfileScope.Workspace, null, planned), "nantes-foundry", 6,
            [
                new("local-profile", "1.0.0", pin.ContentDigest, pin.CanonicalDigest, null, [new(pin)]),
                new("remote-profile", "2.0.0", aep.Digest, aep.Digest, null, []) { Aep = new(new(aep, "remote-profile", "2.0.0", "neutral", aep.Digest), []) }
            ], actions, [new("bootstrap_plan_dependency_unresolved", actions[2].Id)]), longId);
    }
}
