using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Flows.Tests;

[TestClass]
public sealed class FlowCatalogueListingTests
{
    [TestMethod]
    public async Task DiscoveryFillsPagePastHiddenFlowsAndLeavesTheExactOwnerReadable()
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var hidden = new StoredFlow(Flow(owner, "hidden"), "etag-hidden", DateTimeOffset.UnixEpoch);
        var first = new StoredFlow(Flow(owner, "listed-first"), "etag-first", DateTimeOffset.UnixEpoch);
        var second = new StoredFlow(Flow(owner, "listed-second"), "etag-second", DateTimeOffset.UnixEpoch);
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(repo => repo.ListExactAsync(owner, 0, 2, default)).ReturnsAsync(new FlowPage([hidden, first], true));
        repository.Setup(repo => repo.ListExactAsync(owner, 2, 1, default)).ReturnsAsync(new FlowPage([second], false));
        repository.Setup(repo => repo.GetExactAsync(owner, hidden.Value.Id, default)).ReturnsAsync(hidden);
        var policy = new ListingPolicy();
        policy.UnlistedFlows.Add(hidden.Value.Uid);
        var service = new FlowService(repository.Object, TimeProvider.System, [], null!, discoveryPolicy: policy);

        var page = await service.ListVisibleAsync(owner, null, 0, 1, default);
        Assert.AreSame(first, page.Items.Single());
        Assert.IsTrue(page.HasMore);
        Assert.AreSame(hidden, await service.GetExactAsync(owner, hidden.Value.Id, default));
    }

    [TestMethod]
    public async Task HiddenActivePublicationUsesLatestListedImmutableVersionAndRemainsExact()
    {
        var owner = ResourceScopeRef.Workspace(Guid.NewGuid());
        var id = new FlowId("pipeline");
        var flow = Flow(owner, id.Value) with { ActiveVersion = "3.0.0" };
        var older = Publication(flow, "1.0.0", 1);
        var latestListed = Publication(flow, "2.0.0", 2);
        var hidden = Publication(flow, "3.0.0", 3);
        var repository = new Mock<IFlowRepository>(MockBehavior.Strict);
        repository.Setup(repo => repo.ListPublishedVersionsAsync(It.IsAny<IReadOnlyCollection<(ResourceScopeRef, FlowId)>>(), default))
            .ReturnsAsync(new Dictionary<(ResourceScopeRef, FlowId), string>());
        repository.Setup(repo => repo.ListVersionsExactAsync(owner, id, default)).ReturnsAsync([older, latestListed, hidden]);
        repository.Setup(repo => repo.GetVersionExactAsync(owner, id, hidden.Value.Version, default)).ReturnsAsync(hidden);
        var policy = new ListingPolicy();
        var hiddenCandidate = FlowPublicationCandidate.Create(flow, hidden.Value.Version);
        policy.UnlistedPublications.Add(hiddenCandidate);
        var service = new FlowService(repository.Object, TimeProvider.System, [], null!, discoveryPolicy: policy);

        var catalogue = await service.ListCataloguePublicationsAsync([flow], default);
        Assert.AreEqual(new FlowCataloguePublication(null, latestListed.Value.Version), catalogue[(owner, id)]);
        CollectionAssert.AreEqual(new[] { older, latestListed }, (await service.ListCatalogueVersionsAsync(flow, default)).ToArray());
        Assert.AreSame(hidden, await service.GetVersionExactAsync(owner, id, hidden.Value.Version, default));

        policy.UnlistedPublications.Remove(hiddenCandidate);
        var relisted = await service.ListCataloguePublicationsAsync([flow], default);
        Assert.AreEqual(new FlowCataloguePublication(hidden.Value.Version, hidden.Value.Version), relisted[(owner, id)]);
    }

    private static FlowResource Flow(ResourceScopeRef owner, string name) => new(owner, new FlowId(name), name, null, "4.0.0", true, null,
        new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "assistant")), new Dictionary<string, string>(),
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

    private static StoredFlowVersion Publication(FlowResource flow, string version, int age)
    {
        var timestamp = DateTimeOffset.UnixEpoch.AddDays(age);
        return new(new FlowVersion(flow.ScopeRef, flow.Id, version, null, flow.Definition, flow.Metadata, timestamp)
        {
            ResourceUid = flow.Uid
        }, $"etag-{version}", timestamp);
    }

    private sealed class ListingPolicy : IFlowDiscoveryPolicy
    {
        public readonly HashSet<Guid> UnlistedFlows = [];
        public readonly HashSet<FlowPublicationCandidate> UnlistedPublications = [];

        public Task<bool> CanDiscoverAsync(FlowResource flow, ResourceScopeRef consumerScopeRef, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<IReadOnlySet<Guid>> FindUnlistedFlowsAsync(IReadOnlyCollection<Guid> flowUids, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlySet<Guid>>(flowUids.Where(UnlistedFlows.Contains).ToHashSet());

        public Task<IReadOnlySet<FlowPublicationCandidate>> FindUnlistedPublicationsAsync(IReadOnlyCollection<FlowPublicationCandidate> publications,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlySet<FlowPublicationCandidate>>(publications.Where(UnlistedPublications.Contains).ToHashSet());
    }
}
