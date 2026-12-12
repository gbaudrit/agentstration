using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;

namespace Agentstration.DataSources.Tests;

[TestClass]
public sealed class DatasetLifecyclePolicyTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void DirectAcquisitionRequiresPermissionAndRetainedPoliciesRequireStorage()
    {
        var native = new DataSourceDatasetProperties(null, new(Write: true), null!);
        Assert.AreEqual("data_source_direct_permission_required", Assert.ThrowsExactly<DataSourceValidationException>(() => DataSourceDatasetCompositionService.ValidateLifecycle(native)).Code);
        DataSourceDatasetCompositionService.ValidateLifecycle(native with { Lifecycle = new() { AllowDirect = true } });
        foreach (var policy in new DataSourceAcquisitionPolicy[]
        { new() { AllowDirect = true, TimeToLive = TimeSpan.FromHours(1) }, new() { AllowDirect = true, KeepHistory = true, HistoryRetention = TimeSpan.FromDays(1) } })
            Assert.AreEqual("data_source_retained_storage_required", Assert.ThrowsExactly<DataSourceValidationException>(() => DataSourceDatasetCompositionService.ValidateLifecycle(native with { Lifecycle = policy })).Code);
    }
}
