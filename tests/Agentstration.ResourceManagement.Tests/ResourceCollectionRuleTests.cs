using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Tests;

[TestClass]
public sealed class ResourceCollectionRuleTests
{
    private static readonly ResourceScopeRef Tenant = ResourceScopeRef.Tenant(Guid.NewGuid());
    private static readonly ResourceScopeRef Workspace = ResourceScopeRef.Workspace(Guid.NewGuid());
    private static readonly ResourceAccessAction[] Actions = [ResourceAccessAction.Discover, ResourceAccessAction.Use];

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AllFreezesReviewedIdentitiesUnlessFutureContributionsAreExplicit(bool includeFuture)
    {
        var first = Node("Tool", enabled: false);
        var future = Node("Tool", enabled: false);
        var parent = Parent(first, includeFuture);
        var graph = Graph([parent, first, future], new() { [parent.Identity.Uid] = [first.Identity.Uid, future.Identity.Uid] });
        Assert.IsTrue(Use(graph, first));
        Assert.IsTrue(graph.Describe(first.Identity.Uid).Enabled);
        Assert.AreEqual(includeFuture, Use(graph, future));
        Assert.AreEqual(includeFuture, graph.Describe(future.Identity.Uid).Enabled);
    }

    [TestMethod]
    public void ExplicitMemberDenialAndDeactivationOverrideCollectionDefaults()
    {
        var tool = Node("Tool") with { OperationalEnabled = false };
        tool = tool with { Policy = new(ResourceAccessGraph.Identity(tool.Identity), [new(Workspace, []) { DeniedActions = Actions }]) };
        var parent = Parent(tool, true);
        var graph = Graph([parent, tool], new() { [parent.Identity.Uid] = [tool.Identity.Uid] });
        Assert.IsFalse(Use(graph, tool));
        Assert.IsFalse(graph.Describe(tool.Identity.Uid).Enabled);
        graph = Graph([parent, tool with { Policy = null, OperationalEnabled = null }], new() { [parent.Identity.Uid] = [tool.Identity.Uid] });
        Assert.IsTrue(Use(graph, tool));
        Assert.IsTrue(graph.Describe(tool.Identity.Uid).Enabled);
    }

    [TestMethod]
    public void ParentRevocationMakesConfiguredCollectionAccessIneffective()
    {
        var tool = Node("Tool");
        var parent = Parent(tool, true);
        var revoked = parent with { Policy = null };
        var graph = Graph([revoked, tool], new() { [parent.Identity.Uid] = [tool.Identity.Uid] });
        Assert.IsFalse(Use(graph, tool));
        Assert.IsNotNull(revoked.CollectionRule!.Access);
        Assert.IsTrue(Use(Graph([parent, tool], new() { [parent.Identity.Uid] = [tool.Identity.Uid] }), tool));
    }

    [TestMethod]
    public void MultipleToolSetsUseTheNarrowerActivationDefaultAndDisabledWins()
    {
        var tool = Node("Tool");
        var extension = Parent(tool, true);
        var first = Node("ToolSet") with { DeclaredEnabled = null };
        var second = Node("ToolSet") with { DeclaredEnabled = null };
        first = first with { CollectionRule = new(ResourceAccessGraph.Identity(first.Identity)) { Enabled = true } };
        second = second with { CollectionRule = new(ResourceAccessGraph.Identity(second.Identity)) { Enabled = false } };
        var memberships = new Dictionary<Guid, Guid[]> { [extension.Identity.Uid] = [tool.Identity.Uid],
            [first.Identity.Uid] = [tool.Identity.Uid], [second.Identity.Uid] = [tool.Identity.Uid] };
        var graph = Graph([extension, first, second, tool], memberships);
        Assert.IsFalse(graph.Describe(tool.Identity.Uid).Enabled);
        Assert.IsTrue(Graph([extension, first, second, tool with { OperationalEnabled = true }], memberships).Describe(tool.Identity.Uid).Enabled);
    }

    [TestMethod]
    [DataRow("stale")]
    [DataRow("foreign")]
    [DataRow("invalid")]
    public void StaleForeignOrUnverifiedCollectionsCannotApplyDefaults(string failure)
    {
        var tool = Node("Tool", enabled: false);
        var parent = Parent(tool, true);
        if (failure == "stale") parent = parent with { CollectionRule = parent.CollectionRule! with { Parent = parent.CollectionRule.Parent with { Uid = Guid.NewGuid() } } };
        if (failure == "foreign") parent = parent with { Identity = parent.Identity with { ScopeRef = Tenant } };
        var graph = Graph([parent, tool], new() { [parent.Identity.Uid] = [tool.Identity.Uid] }, failure != "invalid");
        Assert.IsFalse(Use(graph, tool));
        Assert.IsFalse(graph.Describe(tool.Identity.Uid).Enabled);
    }

    [TestMethod]
    public void RemovedMembershipAndRecreatedMembersDoNotRetainSnapshotDefaults()
    {
        var tool = Node("Tool", enabled: false);
        var parent = Parent(tool, false);
        var replacement = tool with { Identity = tool.Identity with { Uid = Guid.NewGuid() } };
        var graph = Graph([parent, replacement], new() { [parent.Identity.Uid] = [replacement.Identity.Uid] });
        Assert.IsFalse(Use(graph, replacement));
        Assert.IsFalse(graph.Describe(replacement.Identity.Uid).Enabled);
        Assert.IsFalse(Use(Graph([parent, tool], new() { [parent.Identity.Uid] = [] }), tool));
    }

    [TestMethod]
    public void DiscoverOnlyParentDoesNotAuthorizeUseAndDirectWorkspaceAccessIsPreserved()
    {
        var tool = Node("Tool");
        var parent = Parent(tool, true);
        parent = parent with { Policy = new(ResourceAccessGraph.Identity(parent.Identity), []) { AllDescendantActions = [ResourceAccessAction.Discover] } };
        var memberships = new Dictionary<Guid, Guid[]> { [parent.Identity.Uid] = [tool.Identity.Uid] };
        var graph = Graph([parent, tool], memberships);
        Assert.IsTrue(graph.Evaluate(ResourceAccessGraph.Identity(tool.Identity), Workspace, [Tenant, ResourceScopeRef.Instance], ResourceAccessAction.Discover).Allowed);
        Assert.IsFalse(Use(graph, tool));
        parent = parent with { Policy = parent.CollectionRule!.Access };
        parent = parent with { CollectionRule = parent.CollectionRule! with { Access = new(ResourceAccessGraph.Identity(parent.Identity), [new(Tenant, [], true) { DeniedActions = Actions }]) } };
        tool = tool with { Policy = new(ResourceAccessGraph.Identity(tool.Identity), [new(Workspace, Actions)]) };
        Assert.IsTrue(Use(Graph([parent, tool], memberships), tool));
    }

    [TestMethod]
    public void CollectionDenialPrecedesToolSetInheritanceWhileDirectMemberAccessRemainsExplicit()
    {
        var tool = Node("Tool");
        var parent = Parent(tool, true) with { Identity = Node("ToolSet").Identity, DeclaredEnabled = null };
        var identity = ResourceAccessGraph.Identity(parent.Identity);
        parent = parent with { Policy = new(identity, []) { AllDescendantActions = Actions },
            CollectionRule = new(identity) { Access = new(identity, [new(Workspace, []) { DeniedActions = Actions }]) } };
        var memberships = new Dictionary<Guid, Guid[]> { [parent.Identity.Uid] = [tool.Identity.Uid] };
        Assert.IsFalse(Use(Graph([parent, tool], memberships), tool));
        tool = tool with { Policy = new(ResourceAccessGraph.Identity(tool.Identity), [new(Workspace, Actions)]) };
        Assert.IsTrue(Use(Graph([parent, tool], memberships), tool));
    }

    [TestMethod]
    public void AConsumerCreatedToolSetCannotDelegateThroughAnUnverifiedMembershipList()
    {
        var tool = Node("Tool", enabled: false);
        var set = Node("ToolSet") with { DeclaredEnabled = null };
        var policy = new ResourceAccessPolicy(ResourceAccessGraph.Identity(set.Identity), []) { AllDescendantActions = Actions };
        set = set with { Policy = policy, CollectionRule = new(ResourceAccessGraph.Identity(set.Identity)) { Enabled = true, Access = policy } };
        var graph = new ResourceAccessGraph(new[] { set, tool }.ToDictionary(value => value.Identity.Uid), [new UntrustedSet(set.Identity.Uid, tool.Identity.Uid)]);
        Assert.IsFalse(Use(graph, tool));
        Assert.IsFalse(graph.Describe(tool.Identity.Uid).Enabled);
    }

    [TestMethod]
    public void ProviderAvailabilityUsesEffectiveCollectionActivationAndRetainsExplicitDeactivation()
    {
        var provider = Node("ToolProvider", enabled: false) with { Available = true };
        var tool = Node("Tool", enabled: false) with { Available = true };
        var extension = Parent(tool, true);
        var memberships = new Dictionary<Guid, Guid[]> { [extension.Identity.Uid] = [provider.Identity.Uid, tool.Identity.Uid] };
        ResourceAccessGraph Build(ResourceAccessDocument current) => new(new[] { extension, current, tool }.ToDictionary(value => value.Identity.Uid),
            [new Relations(memberships, true), new ProviderDependency(tool.Identity.Uid, provider.Identity.Uid)]);
        Assert.IsTrue(Build(provider).Describe(tool.Identity.Uid).Available);
        Assert.IsFalse(Build(provider with { OperationalEnabled = false }).Describe(tool.Identity.Uid).Available);
    }

    private sealed class UntrustedSet(Guid parent, Guid tool) : IResourceAccessRelationshipProvider
    {
        public ResourceAccessRelationships Describe(ResourceAccessDocument resource, IReadOnlyDictionary<Guid, ResourceAccessDocument> documents) =>
            resource.Identity.Uid == parent ? new() { Collection = true, Members = [tool] } : new();
    }
    private sealed class ProviderDependency(Guid tool, Guid provider) : IResourceAccessRelationshipProvider
    {
        public ResourceAccessRelationships Describe(ResourceAccessDocument resource, IReadOnlyDictionary<Guid, ResourceAccessDocument> documents) =>
            resource.Identity.Uid == tool ? new() { OperationalPrerequisites = [provider] } : new();
    }

    private static ResourceAccessDocument Node(string kind, bool enabled = true) => new(
        new(Guid.NewGuid(), ResourceScopeRef.Instance, ResourceNamespace.Default, kind, Guid.NewGuid().ToString("N"), 1, null, "resource"),
        ResourceGovernance.User, JsonSerializer.SerializeToElement(new { }), null) { DeclaredEnabled = enabled };
    private static ResourceAccessDocument Parent(ResourceAccessDocument member, bool includeFuture)
    {
        var parent = Node("ExtensionRegistration") with { DeclaredEnabled = null };
        var policy = new ResourceAccessPolicy(ResourceAccessGraph.Identity(parent.Identity), []) { AllDescendantActions = Actions };
        return parent with { Policy = policy, CollectionRule = new(ResourceAccessGraph.Identity(parent.Identity))
        { Enabled = true, Access = policy, ActivationMembers = includeFuture ? null : [member.Identity.Uid], AccessMembers = includeFuture ? null : [member.Identity.Uid] } };
    }
    private static ResourceAccessGraph Graph(ResourceAccessDocument[] nodes, Dictionary<Guid, Guid[]> memberships, bool valid = true) =>
        new(nodes.ToDictionary(value => value.Identity.Uid), [new Relations(memberships, valid)]);
    private static bool Use(ResourceAccessGraph graph, ResourceAccessDocument node) =>
        graph.Evaluate(ResourceAccessGraph.Identity(node.Identity), Workspace, [Tenant, ResourceScopeRef.Instance], ResourceAccessAction.Use).Allowed;
    private sealed class Relations(Dictionary<Guid, Guid[]> memberships, bool valid) : IResourceAccessRelationshipProvider
    {
        public ResourceAccessRelationships Describe(ResourceAccessDocument resource, IReadOnlyDictionary<Guid, ResourceAccessDocument> documents) =>
            new() { Valid = valid, Collection = memberships.ContainsKey(resource.Identity.Uid), Members = memberships.GetValueOrDefault(resource.Identity.Uid) ?? [],
                InheritFrom = memberships.Where(value => value.Value.Contains(resource.Identity.Uid) && documents[value.Key].Identity.Kind == "ToolSet").Select(value => value.Key).ToArray(),
                Prerequisites = memberships.Where(value => value.Value.Contains(resource.Identity.Uid) && documents[value.Key].Identity.Kind == "ExtensionRegistration").Select(value => value.Key).ToArray() };
    }
}
