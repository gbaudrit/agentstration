using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DataSourceDatasetAdmissionTests
{
    [TestMethod]
    public async Task DatasetCannotEscapeTheResolvedStorageEnvelope()
    {
        var owner = ResourceScopeRef.Instance;
        var context = new CurrentRequestContext();
        using var request = context.PushSystem();
        var store = new MemoryResourceStore(context);
        var operation = new DatasetOperationFixture(store, context, owner, TimeProvider.System);
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var envelopeSchema = StoragePlatformResourceProvisioner.LocalEnvelopeSchema;
        var version = new StorageTypeVersionDescriptor
        {
            Version = StoragePlatformResourceProvisioner.LocalTypeVersion,
            ConfigurationSchema = schema,
            SchemaDigest = StorageDigests.Schema(schema),
            EnvelopeSchema = envelopeSchema,
            EnvelopeSchemaDigest = StorageDigests.Schema(envelopeSchema),
            Capabilities = new() { List = true, Stat = true, Read = true, Write = true }
        };
        var type = new StorageTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.StorageType,
            Metadata = new() { Name = StoragePlatformResourceProvisioner.LocalTypeName },
            ScopeRef = owner,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Governance = ResourceGovernance.Core("storage.local", version.Version),
            Definition = new() { DisplayName = "Local storage", PreferredVersion = version.Version, Versions = [version] }
        };
        var storage = new StorageResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Metadata = new() { Name = "bounded" },
            ScopeRef = owner,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Bounded local storage",
                Type = new()
                {
                    Type = new(type.Name, owner),
                    TypeUid = type.Uid,
                    Version = version.Version,
                    SchemaDigest = version.SchemaDigest,
                    ContractDigest = version.ContractDigest
                },
                Configuration = JsonSerializer.SerializeToElement(new { }),
                Envelope = JsonSerializer.SerializeToElement(new { list = true, stat = true, read = true, write = true, prefix = "permitted/" })
            }
        };
        store.Add(type);
        store.Add(storage);
        operation.GrantUse(type);
        operation.GrantUse(storage);
        var storageReference = new StorageRevisionReference(new(owner, storage.Namespace, storage.Kind, storage.Name),
            storage.Uid, storage.Generation, StorageDigests.Binding(storage.Definition));
        var source = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            Metadata = new() { Name = "bounded-input" },
            ScopeRef = owner,
            Definition = new() { DisplayName = "Bounded input", Dataset = new(storageReference, new(Write: true), operation.Acquisition) }
        };
        var scopes = new Mock<IResourceScopeResolver>(MockBehavior.Loose);
        scopes.Setup(port => port.ResolveAsync(owner, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedResourceScope(new(1, owner, ResourceScopeKind.Instance, "Instance", null), []));
        var storageManagement = new StorageManagementService(store, null!, new(scopes.Object), operation.Access.Object, null!,
            new StorageTypeAvailabilityProvider(store, context), [], context, null!, null!, TimeProvider.System, [new LocalStorageDefinitionValidator()]);
        var content = new StorageContentGateway(storageManagement, store, context, null!, null!, null!,
            new EphemeralDataProtectionProvider(), TimeProvider.System);
        var local = new LocalStoragePublicationGateway(storageManagement, content, store, null!, context, null!, TimeProvider.System);
        var publications = new StoragePublicationGateway(local, null!, storageManagement, context);
        var compositions = new DataSourceDatasetCompositionService(operation.Operations, storageManagement, null!, publications: publications);
        var management = new DataSourceManagementService(store, null!, null!, null!, null!, null!, context, null!, datasets: compositions);

        var refusal = await Assert.ThrowsExactlyAsync<StorageException>(() => management.CreateAsync(source, default));

        Assert.AreEqual("storage_content_forbidden", refusal.Code);
        Assert.AreEqual(403, refusal.StatusCode);
        Assert.AreEqual(0, store.Writes);
    }

    [TestMethod]
    public async Task ActiveDatasetAcquisitionRejectsASecondStartBeforeDispatch()
    {
        var fixture = new DataSourceAcquisitionFixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        var (source, compositions) = fixture.PrepareAdmission();
        var pending = fixture.Acquisition(source, "pending", DataSourceAcquisitionState.Pending);
        fixture.Store.Add(pending);
        fixture.Flow.Setup(port => port.ObserveAsync(pending.WorkspaceId, pending.FlowRunId, pending.TenantId, pending.CreatedBy, default))
            .ReturnsAsync(new DataSourceFlowRunSnapshot(pending.FlowRunId, DataSourceAcquisitionState.Pending, null, null, null, null));

        var refusal = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() =>
            fixture.Datasets(compositions).StartAsync(source, JsonSerializer.SerializeToElement(new { }), null, null, default));

        Assert.AreEqual("data_source_acquisition_already_running", refusal.Code);
        Assert.AreEqual(0, fixture.Store.Writes);
        fixture.Flow.Verify(port => port.StartAsync(It.IsAny<DataSourceFlowRunRequest>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [TestMethod]
    public async Task CancelledDatasetAcquisitionDoesNotExposeContent()
    {
        var fixture = new DataSourceAcquisitionFixture();
        using var request = fixture.Context.PushInstance(fixture.Caller);
        fixture.AllowExecution();
        var pending = fixture.Acquisition(fixture.Source, "pending", DataSourceAcquisitionState.Pending);
        fixture.Store.Add(pending);
        var started = new DataSourceFlowRunSnapshot(pending.FlowRunId, DataSourceAcquisitionState.Pending, null, null, null, null);
        var cancelled = started with { State = DataSourceAcquisitionState.Cancelled, CompletedAt = DateTimeOffset.UnixEpoch };
        var current = started;
        fixture.Flow.Setup(port => port.ObserveAsync(pending.WorkspaceId, pending.FlowRunId, pending.TenantId, pending.CreatedBy, default))
            .ReturnsAsync(() => current);
        fixture.Flow.Setup(port => port.CancelAsync(pending.WorkspaceId, pending.FlowRunId, pending.TenantId, pending.CreatedBy, default))
            .ReturnsAsync(() => current = cancelled);
        var audit = new Mock<ISecurityAuditWriter>(MockBehavior.Loose);
        var entry = new SecurityAuditWrite(SecurityAuditActions.DataSourceAcquisitionCancelled, ActorPrincipalId: pending.CreatedBy,
            TenantId: pending.TenantId, WorkspaceId: pending.WorkspaceId, ReasonCode: pending.Name);
        audit.Setup(port => port.WriteAsync(entry, default)).Returns(Task.CompletedTask);
        var acquisitions = fixture.Acquisitions(audit.Object);
        var datasets = fixture.Datasets();

        var outcome = await acquisitions.CancelAsync(pending.Namespace, pending.Name, default);
        var refusal = await Assert.ThrowsExactlyAsync<DataSourceAcquisitionException>(() => datasets.ReadAsync(outcome.Value, 0, 100, default));

        Assert.AreEqual(DataSourceAcquisitionState.Cancelled, outcome.Value.State);
        Assert.IsNull(outcome.Value.Content);
        Assert.AreEqual("data_source_content_unavailable", refusal.Code);
        fixture.VerifyNoContentReads();
    }
}
