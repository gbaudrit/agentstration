using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DataSourceHistoricalVersionTests
{
    [TestMethod]
    public async Task BoundedHistoricalReadReturnsTheRequestedBytesAndOffset()
    {
        const long offset = 2;
        const int maximumBytes = 4;
        var expected = "abcd"u8.ToArray();
        using var cancellation = new CancellationTokenSource();
        var fixture = new DataSourceAcquisitionFixture(cancellation.Token);
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var historical = fixture.AddHistoricalAcquisition(fixture.Source, exactContentVersion: true);
        fixture.Storage.Setup(port => port.ReadAsync(historical.Publication!, offset, maximumBytes, cancellation.Token))
            .ReturnsAsync((ReadOnlyMemory<byte>)expected);

        var result = await fixture.Datasets().ReadAsync(historical, offset, maximumBytes, cancellation.Token);

        Assert.AreEqual(historical.Content, result.Item);
        Assert.AreEqual(offset, result.Offset);
        Assert.IsFalse(result.EndOfObject);
        CollectionAssert.AreEqual(expected, Convert.FromBase64String(result.ContentBase64));
    }

    [TestMethod]
    public async Task ReadRejectsAMismatchedHistoricalVersionBeforeOpeningStorage()
    {
        var fixture = new DataSourceAcquisitionFixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var historical = fixture.AddHistoricalAcquisition(fixture.Source);

        var error = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => fixture.Datasets().ReadAsync(historical, 0, 1, default));

        Assert.AreEqual("data_source_content_version_unavailable", error.Code);
        fixture.VerifyNoContentReads();
    }

    [TestMethod]
    public async Task HistoryReturnsTheExactRecordWhenItsContentVersionIsUnavailable()
    {
        var fixture = new DataSourceAcquisitionFixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var historical = fixture.AddHistoricalAcquisition(fixture.Source);
        var acquisitions = fixture.Acquisitions();

        var listed = await acquisitions.ListAsync(fixture.Source.Namespace, fixture.Source.Name, fixture.Owner, default);

        Assert.AreEqual(historical, listed.Single());
        Assert.AreEqual(0, fixture.Store.Writes);
        fixture.VerifyNoContentReads();
    }

    [TestMethod]
    public async Task UnavailableHistoricalVersionDoesNotBlockAdmissionOfANewAcquisition()
    {
        var fixture = new DataSourceAcquisitionFixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var (source, compositions) = fixture.PrepareAdmission();
        var historical = fixture.AddHistoricalAcquisition(source);
        DataSourceFlowRunRequest? dispatched = null;
        fixture.Flow.Setup(port => port.GetAsync(fixture.Caller.WorkspaceId,
                It.Is<string>(run => run != historical.FlowRunId), fixture.Caller.TenantId, fixture.Caller.PrincipalId, default))
            .ReturnsAsync((DataSourceFlowRunSnapshot?)null);
        fixture.Flow.Setup(port => port.StartAsync(It.Is<DataSourceFlowRunRequest>(run => run.WorkspaceId == fixture.Caller.WorkspaceId
                && run.TenantId == fixture.Caller.TenantId && run.PrincipalId == fixture.Caller.PrincipalId && run.LogicalScopeRef == fixture.Owner), default))
            .Callback<DataSourceFlowRunRequest, CancellationToken>((run, _) => dispatched = run)
            .ReturnsAsync((DataSourceFlowRunRequest run, CancellationToken _) => new DataSourceFlowRunSnapshot(
                run.RunId, DataSourceAcquisitionState.Pending, null, null, null, null));

        var accepted = await fixture.Datasets(compositions).StartAsync(source, Object(), "fresh-request", null, default);

        Assert.AreNotEqual(historical.Uid, accepted.Value.Uid);
        Assert.AreNotEqual(historical.FlowRunId, accepted.Value.FlowRunId);
        Assert.AreEqual(DataSourceAcquisitionState.Pending, accepted.Value.State);
        Assert.IsNotNull(dispatched);
        Assert.AreEqual(accepted.Value.FlowRunId, dispatched.RunId);
        Assert.AreEqual(accepted.Value.Name, dispatched.Input.GetProperty("acquisitionId").GetString());
        Assert.AreEqual(source.Uid, accepted.Value.DataSourceUid);
        Assert.IsTrue(accepted.Value.Dataset!.DurablePublication);
        var historicalAddress = new ScopedResourceAddress(fixture.Workspace, historical.Namespace, historical.Kind, historical.Name);
        var retained = await fixture.Store.GetExactAsync<DataSourceAcquisitionResource>(historicalAddress, default);
        Assert.AreEqual(historical, retained!.Value);
        Assert.AreEqual(1, fixture.Store.Writes);
        fixture.VerifyNoContentReads();
    }

    private static JsonElement Object() => JsonSerializer.SerializeToElement(new { });
}
