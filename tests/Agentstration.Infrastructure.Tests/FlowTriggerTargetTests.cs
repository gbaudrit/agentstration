using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Triggers;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Triggers;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class FlowTriggerTargetTests
{
    [TestMethod]
    public async Task TargetValidatorAllowsPackNamespaceWithinWorkspaceAndRejectsAnotherWorkspaceAsync()
    {
        var workspace = ResourceScopeRef.Workspace(Guid.Parse("fb93169c-6066-41f2-b3eb-a44c57994218"));
        var otherWorkspace = ResourceScopeRef.Workspace(Guid.Parse("0deb65b2-c097-44ac-aabe-810e4c746ecd"));
        var tenant = ResourceScopeRef.Tenant(Guid.Parse("51acc3c1-1606-488e-b58b-ab933a150df1"));
        var packNamespace = new ResourceNamespace("agentstration.installed-pack");
        var repository = new Mock<IFlowRepository>(MockBehavior.Loose);
        var local = PublishedFlow(workspace, new FlowId("pack-flow", packNamespace));
        var foreign = PublishedFlow(otherWorkspace, new FlowId("foreign-flow", packNamespace));
        var published = new FlowVersion(workspace, local.Id, local.Version, null, local.Definition, local.Metadata,
            DateTimeOffset.UnixEpoch, DefinitionHash: FlowDefinitionHash.Compute(local.Definition));
        repository.Setup(r => r.GetExactAsync(workspace, local.Id, default))
            .ReturnsAsync(new StoredFlow(local, "flow-etag", local.UpdatedAt));
        repository.Setup(r => r.GetVersionExactAsync(workspace, local.Id, published.Version, default))
            .ReturnsAsync(new StoredFlowVersion(published, "version-etag", published.PublishedAt));
        repository.Setup(r => r.GetExactAsync(otherWorkspace, foreign.Id, default))
            .ReturnsAsync(new StoredFlow(foreign, "foreign-etag", foreign.UpdatedAt));
        var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Loose);
        scopes.Setup(s => s.ResolveAsync(workspace, default)).ReturnsAsync(new ResolvedResourceScope(
            new(3, workspace, ResourceScopeKind.Workspace, workspace.TargetKey, 2),
            [new(2, tenant, ResourceScopeKind.Tenant, tenant.TargetKey, 1),
                new(1, ResourceScopeRef.Instance, ResourceScopeKind.Instance, ResourceScopeRef.Instance.TargetKey, null)]));
        var flows = new FlowService(repository.Object, TimeProvider.System, [], schemaBindingResolver: null!,
            scopeHierarchies: [new ResourceFlowScopeHierarchy(scopes.Object)]);
        var validator = new FlowTriggerTargetValidator(flows, accessPolicies: null!);
        var localTarget = new TriggerFlowTarget { Name = local.Id.Value, Namespace = packNamespace };
        var foreignTarget = new TriggerFlowTarget { Name = foreign.Id.Value, Namespace = packNamespace };

        var resolved = await validator.ResolveAsync(ResourceNamespace.Default, localTarget, workspace, requireUse: false, default);
        var rejected = await Assert.ThrowsExactlyAsync<TriggerValidationException>(() =>
            validator.ResolveAsync(ResourceNamespace.Default, foreignTarget, workspace, requireUse: false, default));

        Assert.AreEqual(packNamespace, resolved.Namespace);
        Assert.AreEqual(workspace, resolved.ScopeRef);
        Assert.AreEqual(published.Version, resolved.Version);
        Assert.AreEqual(local.Uid, resolved.Uid);
        Assert.AreEqual(published.DefinitionHash, resolved.DefinitionHash);
        Assert.AreEqual("trigger_target_not_discoverable", rejected.Code);
        repository.Verify(r => r.GetExactAsync(otherWorkspace, foreign.Id, It.IsAny<CancellationToken>()), Times.Never());
    }

    private static FlowResource PublishedFlow(ResourceScopeRef owner, FlowId id)
    {
        const string version = "1.0.0";
        return new(owner, id, id.Value, null, version, true, version,
            new DirectFlowDefinition(new(FlowTargetKind.Agent, "deterministic-agent")),
            new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);
    }
}
