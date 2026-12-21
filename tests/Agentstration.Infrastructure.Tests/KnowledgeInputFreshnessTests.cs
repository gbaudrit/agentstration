using Agentstration.DataSources.Contracts;
using Agentstration.Infrastructure.Flows;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class KnowledgeInputFreshnessTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly KnowledgeDataSourceBinding Binding = new() { Name = "input", DataSource = new("source") };

    [TestMethod]
    [DataRow(-1L, null, false)]
    [DataRow(0L, null, true)]
    [DataRow(1L, null, true)]
    [DataRow(0L, "pinned", false)]
    public void NativeAcquisitionRefreshesAtItsTtlUnlessTheRequestPinsAnAcquisition(long ticksFromExpiry, string? acquisitionId, bool refresh)
    {
        var binding = Binding with { MaximumAge = TimeSpan.FromSeconds(1), RefreshIfNecessary = false };
        var policy = new DataSourceAcquisitionPolicy { TimeToLive = TimeSpan.FromHours(1) };
        var completed = Now.AddHours(-1).AddTicks(-ticksFromExpiry);
        var clock = new FixedClock();

        Assert.AreEqual(refresh, KnowledgeInputFreshness.RequiresRefresh(acquisitionId, binding, policy, false, completed, clock));
        Assert.AreEqual(ticksFromExpiry >= 0, KnowledgeInputFreshness.IsStale(binding, policy, false, completed, clock));
    }

    [TestMethod]
    [DataRow(-1L, true, false, false, true)]
    [DataRow(0L, true, false, false, true)]
    [DataRow(1L, true, false, false, false)]
    [DataRow(0L, false, false, false, false)]
    [DataRow(0L, true, true, false, false)]
    [DataRow(0L, true, false, true, false)]
    public void FailedRefreshOnlyFallsBackToARetainedAcquisitionWithinTheAcceptedAge(long ticksFromLimit,
        bool optIn, bool directOnly, bool directResult, bool expected)
    {
        var binding = Binding with { AllowStaleOnRefreshFailure = optIn, MaximumFallbackAge = TimeSpan.FromHours(4) };
        var completed = Now.AddHours(-4).AddTicks(-ticksFromLimit);
        var previous = new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            DataSourceScopeRef = ResourceScopeRef.Instance,
            DataSourceUid = Guid.NewGuid(),
            DataSourceName = "source",
            DataSourceNamespace = ResourceNamespace.Default,
            DataSourceGeneration = 1,
            FlowRunId = "source-run",
            State = DataSourceAcquisitionState.Succeeded,
            CorrelationId = "source",
            RequestHash = "accepted",
            CreatedBy = Guid.NewGuid(),
            TenantId = Guid.NewGuid(),
            WorkspaceId = Guid.NewGuid(),
            CreatedAt = completed,
            CompletedAt = completed,
            DirectResult = directResult ? new(2, "digest", completed.AddMinutes(5), "direct-request") : null
        };

        Assert.AreEqual(expected, KnowledgeInputFreshness.AllowsFallback(directOnly, binding, previous, new FixedClock()));
    }

    [TestMethod]
    [DataRow(30, true)]
    [DataRow(60, false)]
    public void FallbackConfigurationRequiresACeilingAtLeastAsLongAsTheSourceTtl(int minutes, bool rejected)
    {
        var binding = Binding with { AllowStaleOnRefreshFailure = true, MaximumFallbackAge = TimeSpan.FromMinutes(minutes) };
        var retention = new StorageRevisionReference(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "source"),
            Guid.NewGuid(), 1, "binding");
        var dataset = new DataSourceDatasetProperties(retention, new(), null!)
        {
            Lifecycle = new() { TimeToLive = TimeSpan.FromHours(1) }
        };

        if (rejected)
        {
            var failure = Assert.ThrowsExactly<KnowledgeSourceValidationException>(() => KnowledgeInputFreshness.ValidateFallback(binding, dataset));
            Assert.AreEqual("knowledge_source_fallback_invalid", failure.Code);
        }
        else
        {
            KnowledgeInputFreshness.ValidateFallback(binding, dataset);
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
