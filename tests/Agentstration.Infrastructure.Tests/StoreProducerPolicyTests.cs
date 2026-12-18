using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class StoreProducerPolicyTests
{
    [TestMethod]
    public void WholeStoreAndEqualEntitySetsOverlap()
    {
        var partition = new StoreProducerWriteScope(Guid.NewGuid());
        Assert.IsTrue(StoreProducerPolicy.Overlaps(new(), partition));
        Assert.IsTrue(StoreProducerPolicy.Overlaps(partition, partition));
        Assert.IsFalse(StoreProducerPolicy.Overlaps(partition, new(Guid.NewGuid())));
    }

    [TestMethod]
    public void PublishingOneProducerDoesNotRefreshOthers()
    {
        var now = DateTimeOffset.UnixEpoch.AddDays(1);
        var scope = ResourceScopeRef.Workspace(Guid.NewGuid());
        var producer = new StoreProducerReference(new(scope, ResourceNamespace.Default, "DataSource", "feed"), Guid.NewGuid(), 1);
        var policy = new StoreProducerFreshnessPolicy(TimeSpan.FromMinutes(5), true, TimeSpan.FromHours(1));
        var first = new StoreProducerBinding(Guid.NewGuid(), new(producer, new(Guid.NewGuid()), policy),
            new(Guid.NewGuid(), "fresh", "digest", now.AddMinutes(-2), now));
        var second = new StoreProducerBinding(Guid.NewGuid(), new(producer, new(Guid.NewGuid()), policy),
            new(Guid.NewGuid(), "older", "digest", now.AddMinutes(-20), now.AddMinutes(-18)), Failure: "refresh-failed");
        var observed = StoreProducerPolicy.ObserveAll([first, second], now);
        Assert.AreEqual(StoreProducerFreshness.Failed, observed.State);
        Assert.AreEqual(StoreProducerFreshness.Fresh, observed.Producers.Single(item => item.Binding.Uid == first.Uid).State);
        Assert.IsTrue(observed.Producers.Single(item => item.Binding.Uid == second.Uid).CanServeStale);
        Assert.AreEqual("older", observed.Producers.Single(item => item.Binding.Uid == second.Uid).Binding.Publication?.Reference);
    }
}
