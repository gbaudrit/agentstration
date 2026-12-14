using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DataSourcePublicationAdmissionTests
{
    [TestMethod]
    [DataRow("flow")]
    [DataRow("workspace")]
    [DataRow("principal")]
    public async Task ForeignPublicationInvocationCannotRegisterAnArtifact(string foreign)
    {
        var owner = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var workspace = ResourceScopeRef.Workspace(owner.WorkspaceId);
        var caller = foreign switch
        {
            "workspace" => owner with { WorkspaceId = Guid.NewGuid() },
            "principal" => owner with { PrincipalId = Guid.NewGuid() },
            _ => owner
        };
        var context = new CurrentRequestContext();
        using var request = context.Push(caller);
        var accepted = new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceAcquisition,
            Metadata = new() { Name = "accepted" },
            ScopeRef = workspace,
            Uid = Guid.NewGuid(),
            Generation = 1,
            LogicalScopeRef = workspace,
            DataSourceScopeRef = workspace,
            DataSourceUid = Guid.NewGuid(),
            DataSourceName = "source",
            DataSourceNamespace = ResourceNamespace.Default,
            DataSourceGeneration = 1,
            CreatedBy = owner.PrincipalId,
            TenantId = owner.TenantId,
            WorkspaceId = owner.WorkspaceId,
            CreatedAt = DateTimeOffset.UnixEpoch,
            Dataset = new(null!, null!, null!, default, default, "datasets", null!) { DurablePublication = true },
            FlowRunId = "accepted-root",
            State = DataSourceAcquisitionState.Running,
            CorrelationId = "acquire",
            RequestHash = "acquire"
        };
        var flows = new Mock<IDataSourceAcquisitionFlowGateway>(MockBehavior.Loose);
        var runId = foreign == "flow" ? "unrelated-flow" : accepted.FlowRunId;
        if (foreign == "flow")
        {
            flows.Setup(port => port.GetAsync(owner.WorkspaceId, runId, owner.TenantId, owner.PrincipalId, default))
                .ReturnsAsync(new DataSourceFlowRunSnapshot(runId, DataSourceAcquisitionState.Running, null, null, null, null)
                { RootFlowRunId = "unrelated-root" });
        }
        var registrar = new Mock<IStoredArtifactRegistrar>(MockBehavior.Loose);
        var store = new MemoryResourceStore(context);
        store.Add(accepted);
        var service = new DataSourceDatasetAcquisitionService(store, context, context, null!, null!, null!, null!, null!, flows.Object,
            TimeProvider.System, registrar.Object);

        var error = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() =>
            service.ExecutePublicationStepAsync(accepted.Name, runId, "register", default));

        Assert.AreEqual("data_source_invocation_invalid", error.Code);
        Assert.AreEqual(0, store.Writes);
        registrar.Verify(port => port.RegisterStoredAsync(It.IsAny<RegisterStoredArtifactRequest>(), It.IsAny<CancellationToken>()), Times.Never());
    }
}
