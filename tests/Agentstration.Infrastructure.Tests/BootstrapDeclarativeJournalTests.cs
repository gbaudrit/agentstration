using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapDeclarativeJournalTests
{
    private static readonly Guid Actor = Guid.Parse("04bb0723-ceb6-49bc-b494-da95f7de8c8a");
    private static readonly Guid ApplicationId = Guid.Parse("39012367-77ff-4888-8edb-cc8024b6d02f");
    private static readonly Guid Tenant = Guid.Parse("55307914-4ea6-474f-afe2-88e79fb36655");
    private static readonly Guid Workspace = Guid.Parse("b2af3746-6b49-4cfd-9ca7-fb5ac1cb6743");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Workspace);
    private static readonly ResourceAddress Parameter = new(ResourceNamespace.Default, "Parameter", "caption");
    private static readonly BootstrapCompositionDependencyRevision Revision = new(Guid.Parse("7c173e25-89ec-443a-b73e-8ee8a156212a"), 1, "created", null);
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(30);
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;

    [TestMethod]
    public void ExpiredWorkerCannotRepeatAnUncertainActionOrCommitThroughAnOldFence()
    {
        var record = Approve(Action("caption"));
        var first = BootstrapDeclarativeJournal.Claim(record, "first", Start, LeaseDuration);
        var running = BootstrapDeclarativeJournal.Begin(first, first.Lease!, "caption", Start);
        var committedByNativeFamily = new BootstrapDeclarativeEffectReceipt(running.Steps[0].Key,
            new(Scope, Parameter.Namespace, Parameter.Kind, Parameter.Name), Revision);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() =>
            BootstrapDeclarativeJournal.Claim(running, "other", Start.AddSeconds(1), LeaseDuration));

        var reconnect = Start.AddSeconds(31);
        var reclaimed = BootstrapDeclarativeJournal.Claim(running, "new", reconnect, LeaseDuration);
        Assert.AreEqual(first.Fence + 1, reclaimed.Fence);
        Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, reclaimed.Steps[0].State);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Begin(reclaimed, reclaimed.Lease!, "caption", reconnect));
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Commit(reclaimed, running.Lease!, "caption", committedByNativeFamily, reconnect));

        var recovered = BootstrapDeclarativeJournal.Commit(reclaimed, reclaimed.Lease!, "caption", committedByNativeFamily, reconnect);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, recovered.Steps[0].State);
        Assert.AreEqual(1, recovered.Steps[0].Attempts);
        Assert.AreSame(recovered, BootstrapDeclarativeJournal.Commit(recovered, reclaimed.Lease!, "caption", committedByNativeFamily, reconnect));
    }

    [TestMethod]
    public void AWorkspaceReceiptMustMatchTheSymbolicApprovalBeforeNativeResourcesHaveAnOwner()
    {
        var workspace = new BootstrapProspectiveWorkspace(Tenant, "nantes-b");
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 2, workspace);
        var plan = BootstrapDeclarativePlanBuilder.Build(Actor, options, new(BootstrapProfileScope.Workspace, null, workspace), null, [],
            [Action("caption") with { Owner = null, DependsOn = ["workspace"] },
             Action("workspace") with { Kind = BootstrapDeclarativeActionKind.CreateWorkspace, Resource = null, Owner = ResourceScopeRef.Tenant(Tenant) }],
            [], default);
        var approved = BootstrapDeclarativeJournal.Approve(ApplicationId, plan, plan.Fingerprint, Actor);
        var first = BootstrapDeclarativeJournal.Claim(approved, "first", Start, LeaseDuration);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Begin(first, first.Lease!, "caption", Start));
        var running = BootstrapDeclarativeJournal.Begin(first, first.Lease!, "workspace", Start, Workspace);
        var receipt = new BootstrapDeclarativeEffectReceipt(running.Steps[0].Key, null, null, new(Tenant, Workspace), WorkspaceName: workspace.Name);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Commit(running, first.Lease!, "workspace",
            receipt with { WorkspaceName = "wrong" }, Start));

        var created = BootstrapDeclarativeJournal.Commit(running, first.Lease!, "workspace", receipt, Start);
        var applying = BootstrapDeclarativeJournal.Begin(created, first.Lease!, "caption", Start);
        var resource = new BootstrapDeclarativeEffectReceipt(applying.Steps[1].Key,
            new(Scope, Parameter.Namespace, Parameter.Kind, Parameter.Name), Revision);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Commit(applying, first.Lease!, "caption",
            resource with { Address = resource.Address!.Value with { ScopeRef = ResourceScopeRef.Instance } }, Start));
        var completed = BootstrapDeclarativeJournal.Commit(applying, first.Lease!, "caption", resource, Start);
        Assert.AreEqual(Workspace, completed.CreatedWorkspace?.WorkspaceId);
        Assert.AreEqual(Revision.Uid, completed.Steps[1].Receipt?.Revision?.Uid);
    }

    [TestMethod]
    public void ProviderWaitAndCancellationPreserveConfirmedWork()
    {
        var approved = Approve(Action("first"), Action("last") with { DependsOn = ["first"] });
        var lease = BootstrapDeclarativeJournal.Claim(approved, "first", Start, LeaseDuration);
        var running = BootstrapDeclarativeJournal.Begin(lease, lease.Lease!, "first", Start);
        var receipt = new BootstrapDeclarativeEffectReceipt(running.Steps[0].Key,
            new(Scope, Parameter.Namespace, Parameter.Kind, Parameter.Name), Revision);
        var completed = BootstrapDeclarativeJournal.Commit(running, lease.Lease!, "first", receipt, Start);
        running = BootstrapDeclarativeJournal.Begin(completed, lease.Lease!, "last", Start);
        var waiting = BootstrapDeclarativeJournal.Interrupt(running, lease.Lease!, "last", BootstrapDeclarativeStepState.AwaitingProvider,
            "provider_unavailable", Start);
        var cancelled = BootstrapDeclarativeJournal.Cancel(waiting, Start.AddSeconds(1));

        Assert.IsTrue(cancelled.CancellationRequested);
        Assert.AreEqual(BootstrapDeclarativeStepState.Cancelled, cancelled.Steps[1].State);
        Assert.AreEqual(receipt, cancelled.Steps[0].Receipt);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapDeclarativeJournal.Begin(cancelled, lease.Lease!, "last", Start.AddSeconds(2)));
    }

    private static BootstrapDeclarativeExecution Approve(params BootstrapDeclarativePlanAction[] actions)
    {
        var plan = BootstrapDeclarativePlanBuilder.Build(Actor, new(BootstrapDeclarativeSelectionMode.Explicit, 2),
            new(BootstrapProfileScope.Workspace, Scope, null), null, [], actions, [], default);
        return BootstrapDeclarativeJournal.Approve(ApplicationId, plan, plan.Fingerprint, Actor);
    }

    private static BootstrapDeclarativePlanAction Action(string id) =>
        new(id, BootstrapDeclarativeActionKind.Create, Parameter, Scope, null, null, ResourceGovernance.User, [], []);
}
