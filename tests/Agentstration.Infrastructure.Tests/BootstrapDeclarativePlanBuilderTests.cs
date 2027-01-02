using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Models;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapDeclarativePlanBuilderTests
{
    private static readonly Guid Actor = Guid.Parse("053694bb-1d62-47fb-a175-64c1dba84a19");
    private static readonly Guid Tenant = Guid.Parse("d53c96d9-09cb-4608-952c-e0b734e3a8b7");
    private static readonly ResourceScopeRef Workspace = ResourceScopeRef.Workspace(Guid.Parse("68d5bf90-07ce-4ea6-9d26-e3a54b7ee448"));
    private static readonly BootstrapDeclarativePlanTarget Target = new(BootstrapProfileScope.Workspace, Workspace, null);
    private static readonly BootstrapDeclarativePlanOptions Options = new(BootstrapDeclarativeSelectionMode.Explicit, 2);
    private static readonly BootstrapCompositionDependencyRevision Revision = new(Guid.Parse("ea9ad408-fde9-4691-a5fa-38d3f8d61620"), 2, "current", null);

    [TestMethod]
    public void EquivalentSelectionsReuseTheFingerprintAndPinTheEffectOrder()
    {
        BootstrapDeclarativePlanAction[] actions =
        [
            Action("agent", BootstrapDeclarativeActionKind.Create) with { DependsOn = ["model"], Reasons = ["selected", "profile"] },
            Action("model", BootstrapDeclarativeActionKind.Retain) with { ExpectedRevision = Revision }
        ];
        BootstrapProfileRevisionEvidence[] profiles =
        [
            new("work", "1.0.0", "raw-work", "canonical-work", null, []),
            new("setup", "2.0.0", "raw-setup", "canonical-setup", null, [])
        ];
        var first = Build(actions, profiles);
        var equivalent = Build([actions[1], actions[0] with { Reasons = ["profile", "selected", "profile"] }], profiles.Reverse().ToArray());

        Assert.IsTrue(first.CanApprove);
        Assert.AreEqual(first.Fingerprint, equivalent.Fingerprint);
        CollectionAssert.AreEqual(new[] { "model", "agent" }, first.Actions.Select(action => action.Id).ToArray());
        BootstrapDeclarativePlanBuilder.RequireApplicable(equivalent, first.Fingerprint, Actor);
        var changes = new[]
        {
            Build(actions, profiles, variant: "foundry"),
            Build(actions, profiles, options: Options with { MaximumEffects = 3 }),
            Build([actions[0], actions[1] with { ExpectedRevision = Revision with { ETag = "changed" } }], profiles),
            Build([actions[0] with { ExpectedGovernance = ResourceGovernance.Core("verified-admission") }, actions[1]], profiles),
            Build(actions, [profiles[0], profiles[1] with { CompositionDigest = "changed-pin" }])
        };
        foreach (var changed in changes)
        {
            Assert.AreNotEqual(first.Fingerprint, changed.Fingerprint);
            Assert.ThrowsExactly<DeclarativeBootstrapException>(() =>
                BootstrapDeclarativePlanBuilder.RequireApplicable(changed, first.Fingerprint, Actor));
        }
        Assert.ThrowsExactly<AuthorizationDeniedException>(() =>
            BootstrapDeclarativePlanBuilder.RequireApplicable(first, first.Fingerprint, Tenant));
    }

    [TestMethod]
    public void SymbolicWorkspacePreservesItsKnownTenantAndCapsDeferredEffects()
    {
        var workspace = new BootstrapProspectiveWorkspace(Tenant, "nantes-b");
        var symbolic = new BootstrapDeclarativePlanTarget(BootstrapProfileScope.Workspace, null, workspace);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 2, workspace);
        BootstrapDeclarativePlanAction[] actions =
        [
            Action("provider", BootstrapDeclarativeActionKind.Create) with { Owner = null, DependsOn = ["workspace"], Deferred = true },
            Action("workspace", BootstrapDeclarativeActionKind.CreateWorkspace) with { Owner = ResourceScopeRef.Tenant(Tenant), Resource = null }
        ];
        var plan = BootstrapDeclarativePlanBuilder.Build(Actor, options, symbolic, "foundry", [], actions, [], default);
        var overBudget = BootstrapDeclarativePlanBuilder.Build(Actor, options with { MaximumEffects = 1 }, symbolic,
            "foundry", [], actions, [], default);

        Assert.IsNull(plan.Target.ExistingScope);
        Assert.AreEqual(workspace, plan.Target.PlannedWorkspace);
        Assert.AreEqual("workspace", plan.Actions[0].Id);
        Assert.IsNull(plan.Actions[1].Owner);
        Assert.IsTrue(plan.CanApprove);
        Assert.IsFalse(overBudget.CanApprove);
        Assert.AreEqual("bootstrap_plan_effect_budget_exceeded", overBudget.Issues.Single().Code);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativePlanBuilder.RequireApplicable(overBudget, overBudget.Fingerprint, Actor));
    }

    [TestMethod]
    public void UnresolvedDependenciesAndProfileRootsInDependencyOnlyModeBlockApproval()
    {
        var blocked = Build([Action("agent", BootstrapDeclarativeActionKind.Create) with { DependsOn = ["missing"] }], []);
        Assert.IsFalse(blocked.CanApprove);
        Assert.Contains(issue => issue.Code == "bootstrap_plan_missing-endpoint", blocked.Issues);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => Build([], [new("work", "1.0.0", "raw", "canonical", null, [])],
            options: Options with { Mode = BootstrapDeclarativeSelectionMode.DependenciesOnly }));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void PackUpgradeCannotBeCombinedWithAnExplicitStoreEffect(bool activate)
    {
        var options = Options with { PackUpgrade = new(Revision.Uid, new(new("fixture", "archive"), "1.0.0", "sha256:pack")) };
        var definition = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default, "StoreProfileDefinition", "memory");
        options = activate
            ? options with { ActivateStoreTool = new(definition with { Kind = "StoreProfileVersion" }, Revision.Uid, "sha256:profile", "retain") }
            : options with { PublishStoreProfile = new(definition, Revision.Uid, "1.0.0") };

        var error = Assert.ThrowsExactly<DeclarativeBootstrapException>(() => Build([], [], options: options));

        Assert.AreEqual("bootstrap_plan_scope_or_budget_invalid", error.Message);
    }

    [TestMethod]
    public void UpgradePlanPinsTheSelectedVariantModelInTheSameWorkspace()
    {
        var archive = new PackArchivePin(new("fixture", "archive"), "1.1.0", "sha256:new");
        var previous = archive with { Version = "1.0.0", ArchiveDigest = "sha256:previous" };
        var pack = new BootstrapPackProfilePin(new(archive, new(archive.Identity.Namespace, "work", "1.0.0"), "work"));
        var declared = new ScopedResourceAddress(Workspace, archive.Identity.Namespace, ModelResourceKinds.ModelProfile, "model");
        var selected = declared with { Name = "model-foundry" };
        var retain = new BootstrapDeclarativePlanAction("model", BootstrapDeclarativeActionKind.Retain, declared.Address, Workspace,
            new(declared, "sha256:model"), Revision, null, [], [])
        { ExpectedPack = pack, RetainedPackVariantModel = selected };
        var options = Options with { PackUpgrade = new(Revision.Uid, previous) };
        BootstrapApprovedPackDeployment[] deployments =
        [
            new(archive, "foundry", ["work"], Revision.Uid, "deployment") { Upgrade = new(previous, Revision.Uid, []) }
        ];

        var plan = Plan(retain);
        Assert.AreEqual(declared, plan.Actions.Single().Manifest?.Target);
        Assert.AreEqual(selected, plan.Actions.Single().RetainedPackVariantModel);
        Assert.AreNotEqual(plan.Fingerprint, Plan(retain with { RetainedPackVariantModel = selected with { Name = "model-other" } }).Fingerprint);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => Build([retain], []));
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() =>
            Plan(retain with { RetainedPackVariantModel = selected with { ScopeRef = ResourceScopeRef.Tenant(Tenant) } }));

        var execution = BootstrapDeclarativeJournal.Approve(Revision.Uid, plan, plan.Fingerprint, Actor);
        var receipt = new BootstrapDeclarativeEffectReceipt(execution.Steps.Single().Key, selected, Revision);
        BootstrapDeclarativeJournal.ValidateReceipt(execution, retain, receipt);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() =>
            BootstrapDeclarativeJournal.ValidateReceipt(execution, retain, receipt with { Address = declared }));

        BootstrapDeclarativePlan Plan(BootstrapDeclarativePlanAction action) =>
            BootstrapDeclarativePlanBuilder.Build(Actor, options, Target, "foundry", [], [action], [], default, packDeployments: deployments);
    }

    private static BootstrapDeclarativePlan Build(IReadOnlyList<BootstrapDeclarativePlanAction> actions,
        IReadOnlyList<BootstrapProfileRevisionEvidence> profiles, string? variant = "ollama", BootstrapDeclarativePlanOptions? options = null) =>
        BootstrapDeclarativePlanBuilder.Build(Actor, options ?? Options, Target, variant, profiles, actions, [], default);

    private static BootstrapDeclarativePlanAction Action(string id, BootstrapDeclarativeActionKind kind) =>
        new(id, kind, new(ResourceNamespace.Default, "Parameter", id), Workspace, null, null, null, [], []);
}
