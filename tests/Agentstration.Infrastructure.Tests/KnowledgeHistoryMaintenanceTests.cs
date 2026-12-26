using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task LocalHistoryPreservesSnapshotsOwnedByAnotherPublicationPartition()
    {
        var fixture = new Fixture();
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var source = fixture.Source with { Definition = fixture.Source.Definition with { Lifecycle = new() } };
        var previous = fixture.Snapshot with { PublishedAt = clock.Now.AddHours(-1) };
        _ = PublishSuccessor(fixture, source, previous, clock.Now);
        var publication = previous.Artifacts.Single().Content!;
        var partition = new ScopedResourceAddress(ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId),
            source.Namespace, KnowledgeResourceKinds.KnowledgeSnapshotObservedState, "alternate-partition");
        var alternate = previous with
        {
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "alternate-snapshot" },
            PublicationPartition = partition,
            Artifacts = [previous.Artifacts.Single() with { Content = publication with { Key = "alternate" } }]
        };
        fixture.Store.Add(alternate);
        // Fill the rest of page one with another partition. Only the local history may be retired.
        for (var index = 3; index < 1000; index++)
            fixture.Store.Add(alternate with { Uid = Guid.NewGuid(), Metadata = new() { Name = $"alternate-{index}" } });
        var olderPublication = publication with { Key = "older-local" };
        var older = previous with
        {
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "older-local" },
            PublishedAt = previous.PublishedAt.AddHours(-1),
            Artifacts = [previous.Artifacts.Single() with { ArtifactId = "older-local", Content = olderPublication }]
        };
        fixture.Store.Add(older);
        var page = await fixture.Store.ListExactAsync<KnowledgeSnapshotResource>(older.ScopeRef!.Value, older.Kind, 1000, 1, default);
        Assert.AreEqual(older.Uid, page.Single().Value.Uid);
        fixture.Store.Add(fixture.Observed with
        {
            Metadata = new() { Name = partition.Name },
            ActiveSnapshotUid = alternate.Uid,
            ActiveSnapshotName = alternate.Name
        });
        var (history, publications) = CreateHistory(fixture, clock, [source], publication.Target);
        publications.Setup(port => port.RetireAsync(publication, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        publications.Setup(port => port.RetireAsync(olderPublication, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await history.MaintainAsync(source, default);

        var local = await ObservedHistoryAsync(fixture);
        Assert.IsTrue(local.RetiredSnapshots.ContainsKey(older.Uid));
        Assert.IsTrue(local.RetiredSnapshots.ContainsKey(previous.Uid));
        Assert.IsFalse(local.RetiredSnapshots.ContainsKey(alternate.Uid));
        Assert.IsFalse(local.RetirementPendingSnapshots.Contains(alternate.Uid));
        publications.Verify(port => port.RetireAsync(publication, It.IsAny<CancellationToken>()), Times.Once());
        publications.Verify(port => port.RetireAsync(olderPublication, It.IsAny<CancellationToken>()), Times.Once());
        publications.Verify(port => port.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DatasetMaintenanceWaitsForPromotionAndProtectsTheCurrentStoreReceipt()
    {
        var fixture = new Fixture(structured: true);
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var publication = fixture.Snapshot.Artifacts.Single().Content!;
        var target = publication.Store!;
        var owner = target.Address.ScopeRef;
        var dataset = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            ScopeRef = owner,
            Metadata = new() { Name = "inventory" },
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Inventory",
                Dataset = new(null, new(Write: true), null!)
                {
                    Structured = new(new(target.Address, target.StoreUid, target.ModelRevisionUid), target.EntitySetUid),
                    Lifecycle = new()
                }
            }
        };
        fixture.Store.Add(dataset);
        var first = Acquisition(fixture, dataset, clock.Now, publication);
        var next = Acquisition(fixture, dataset, clock.Now.AddMinutes(1), publication with
        { Key = "next", Store = target with { PublicationId = "next" } });
        var store = new StoreResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreResourceKinds.Store,
            ScopeRef = owner,
            Metadata = new() { Name = target.Address.Name, Namespace = target.Address.Namespace },
            Uid = target.StoreUid,
            Definition = new("Output", publication.Target.Storage)
        };
        var producer = new StoreProducerReference(new(owner, dataset.Namespace, dataset.Kind, dataset.Name), dataset.Uid, dataset.Generation);
        var binding = new StoreProducerBinding(Guid.NewGuid(), new(producer, new(), new(TimeSpan.FromMinutes(10), true)),
            new(first.Uid, target.PublicationId, target.PublicationDigest, first.CreatedAt, first.CreatedAt));
        var (history, publications) = CreateHistory(fixture, clock, [dataset], publication.Target);
        publications.Setup(port => port.RetireAsync(publication, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        clock.Now = clock.Now.AddHours(1);
        fixture.Store.Add(store);
        fixture.Store.Add(next with { ProducerPublicationPending = true });
        await history.MaintainAsync(next, default);
        fixture.Store.Add(next);
        fixture.Store.Add(store with { Producers = [binding] });
        await history.MaintainAsync(next, default);
        publications.Verify(port => port.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()), Times.Never());

        fixture.Store.Add(store with { Producers = [binding with { Publication = binding.Publication! with { ExecutionUid = next.Uid, Reference = "next" } }] });
        await history.MaintainAsync(next, default);
        publications.Verify(port => port.RetireAsync(publication, It.IsAny<CancellationToken>()), Times.Once());
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task HistoryWindowsExpireIndependentlyAndProtectTheLatestSuccess()
    {
        var fixture = new Fixture();
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var start = clock.Now;
        var source = fixture.Source with
        {
            Definition = fixture.Source.Definition with { Lifecycle = new() { KeepHistory = true, HistoryRetention = TimeSpan.FromHours(2) } }
        };
        var firstSnapshot = fixture.Snapshot with { PublishedAt = start };
        var latestSnapshot = PublishSuccessor(fixture, source, firstSnapshot, start.AddMinutes(2));
        var snapshotPublication = firstSnapshot.Artifacts.Single().Content!;
        var latestSnapshotPublication = latestSnapshot.Artifacts.Single().Content!;
        var dataset = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            ScopeRef = source.ScopeRef,
            Metadata = new() { Name = "history-input" },
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new()
            {
                DisplayName = "History input",
                Dataset = new(snapshotPublication.Target.Storage, new(Write: true, MaximumWriteBytes: 4096), null!)
                {
                    Lifecycle = new() { KeepHistory = true, HistoryRetention = TimeSpan.FromHours(1) }
                }
            }
        };
        fixture.Store.Add(dataset);
        var originalTarget = snapshotPublication.Target with { Policy = snapshotPublication.Target.Policy with { MaximumWriteBytes = 1024 } };
        var first = Acquisition(fixture, dataset, start, new(originalTarget, "first-acquisition", "v1", 2, "first-digest"));
        var latest = Acquisition(fixture, dataset, start.AddMinutes(2), new(originalTarget, "latest-acquisition", "v2", 2, "latest-digest"));
        var (history, publications) = CreateHistory(fixture, clock, [source, dataset], snapshotPublication.Target);
        publications.Setup(p => p.RetireAsync(first.Publication!, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        publications.Setup(p => p.RetireAsync(snapshotPublication, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        clock.Now = start.AddHours(1).AddTicks(-1);
        await history.MaintainAsync(latest, default);
        await history.MaintainAsync(source, default);
        publications.Verify(p => p.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()), Times.Never());

        clock.Now = start.AddHours(1);
        await history.MaintainAsync(latest, default);
        await history.MaintainAsync(source, default);
        var retiredAcquisition = (await fixture.Store.GetExactAsync<DataSourceAcquisitionResource>(
            new(first.ScopeRef!.Value, first.Namespace, first.Kind, first.Name), default))!.Value;
        Assert.AreEqual(clock.Now, retiredAcquisition.ContentRetiredAt);
        Assert.AreEqual(first.Content, retiredAcquisition.Content);
        publications.Verify(p => p.RetireAsync(first.Publication!, It.IsAny<CancellationToken>()), Times.Once());
        publications.Verify(p => p.RetireAsync(snapshotPublication, It.IsAny<CancellationToken>()), Times.Never());

        clock.Now = start.AddHours(2).AddTicks(-1);
        await history.MaintainAsync(source, default);
        publications.Verify(p => p.RetireAsync(snapshotPublication, It.IsAny<CancellationToken>()), Times.Never());

        clock.Now = start.AddHours(2);
        await history.MaintainAsync(source, default);
        var observed = await ObservedHistoryAsync(fixture);
        Assert.AreEqual(clock.Now, observed.RetiredSnapshots[firstSnapshot.Uid]);
        var historical = (await fixture.Snapshots.GetAsync(new(firstSnapshot.Name), default)).Snapshot;
        Assert.IsTrue(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(firstSnapshot), JsonSerializer.SerializeToElement(historical)));

        clock.Now = start.AddHours(4);
        await history.MaintainAsync(latest, default);
        await history.MaintainAsync(source, default);
        publications.Verify(p => p.RetireAsync(snapshotPublication, It.IsAny<CancellationToken>()), Times.Once());
        publications.Verify(p => p.RetireAsync(latestSnapshotPublication, It.IsAny<CancellationToken>()), Times.Never());
        publications.Verify(p => p.RetireAsync(latest.Publication!, It.IsAny<CancellationToken>()), Times.Never());
        Assert.AreEqual(latestSnapshot.Uid, (await ObservedHistoryAsync(fixture)).ActiveSnapshotUid);
        Assert.IsNull((await fixture.Store.GetExactAsync<DataSourceAcquisitionResource>(
            new(latest.ScopeRef!.Value, latest.Namespace, latest.Kind, latest.Name), default))!.Value.ContentRetiredAt);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task CleanupSkipsAlreadyRetiredMetadataAndWaitsForTheExactReadLeaseExpiry()
    {
        var fixture = new Fixture();
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var source = fixture.Source with { Definition = fixture.Source.Definition with { Lifecycle = new() } };
        var previous = fixture.Snapshot with { PublishedAt = clock.Now.AddHours(-1) };
        var successor = PublishSuccessor(fixture, source, previous, clock.Now);
        var publication = previous.Artifacts.Single().Content!;
        var retiredHead = new Dictionary<Guid, DateTimeOffset>();
        for (var index = 0; index < 16; index++)
        {
            var retired = previous with
            {
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = $"retired-fixture-{index}" },
                PublishedAt = previous.PublishedAt.AddDays(-1 - index),
                Artifacts = []
            };
            fixture.Store.Add(retired);
            retiredHead.Add(retired.Uid, clock.Now);
        }
        fixture.Store.Add((await ObservedHistoryAsync(fixture)) with { RetiredSnapshots = retiredHead });
        var expiry = clock.Now.AddMinutes(5);
        fixture.Store.Add(new KnowledgeReadSessionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeAccessService.SessionKind,
            ScopeRef = previous.ScopeRef,
            Metadata = new() { Name = "read-001" },
            SourceUid = source.Uid,
            SnapshotName = previous.Name,
            SnapshotUid = previous.Uid,
            PrincipalId = fixture.Caller.PrincipalId,
            TenantId = fixture.Caller.TenantId,
            ExpiresAt = expiry
        });
        var (history, publications) = CreateHistory(fixture, clock, [source], publication.Target);
        publications.Setup(p => p.RetireAsync(publication, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        clock.Now = expiry.AddTicks(-1);
        await history.MaintainAsync(source, default);

        var claimed = await ObservedHistoryAsync(fixture);
        CollectionAssert.Contains(claimed.RetiringSnapshots.ToArray(), previous.Uid);
        Assert.IsFalse(claimed.RetiredSnapshots.ContainsKey(previous.Uid));
        publications.Verify(p => p.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()), Times.Never());

        clock.Now = expiry;
        await history.MaintainAsync(source, default);

        var cleaned = await ObservedHistoryAsync(fixture);
        Assert.AreEqual(expiry, cleaned.RetiredSnapshots[previous.Uid]);
        Assert.HasCount(17, cleaned.RetiredSnapshots);
        Assert.IsEmpty(cleaned.RetiringSnapshots);
        Assert.AreEqual(successor.Uid, cleaned.ActiveSnapshotUid);
        publications.Verify(p => p.RetireAsync(publication, It.IsAny<CancellationToken>()), Times.Once());
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task AutonomousHistoryPreservesBorrowedPublicationsAndSeparatesCallers()
    {
        var fixture = new Fixture(structured: true);
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var scope = ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId);
        var (definition, initial) = CreateAutonomousProjection(fixture, clock);
        var artifact = fixture.Snapshot.Artifacts.Single();
        var publication = artifact.Content!;
        var target = publication.Store!;
        var projections = new KnowledgeProjectionService(fixture.Store, null!, fixture.Context, fixture.Context,
            fixture.Authorization, fixture.Sources, null!, Mock.Of<IKnowledgeProjectionInputResolver>(),
            null!, null!, fixture.Resolver, new Audit(), fixture.Clock, null!);
        var inline = new KnowledgeProjectionArtifact
        {
            ArtifactId = "json-input",
            Kind = KnowledgeArtifactKind.Inline,
            Disposition = KnowledgeArtifactDisposition.Publishable,
            MediaType = "application/json",
            Digest = "input-digest",
            ContentBase64 = Convert.ToBase64String("[1,2]"u8)
        };
        var first = initial with
        {
            Inputs = [Input("input", inline.ArtifactId, scope) with { AcquiredArtifacts = [inline], PreparedArtifacts = [inline] }],
            Manifest = new() { Artifacts = [inline] }
        };
        var firstSnapshot = fixture.Snapshot with
        {
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = first.SnapshotName! },
            PublishedAt = clock.Now,
            KnowledgeSourceUid = definition.Uid,
            ProjectionId = first.Name,
            ProjectionUid = first.Uid
        };
        var successor = first with
        {
            Metadata = new() { Name = "run-next" },
            Uid = Guid.NewGuid(),
            SnapshotName = "next-publication",
            CreatedAt = clock.Now.AddMinutes(2)
        };
        var nextSnapshot = firstSnapshot with
        {
            Metadata = new() { Name = successor.SnapshotName },
            Uid = Guid.NewGuid(),
            ProjectionId = successor.Name,
            ProjectionUid = successor.Uid,
            Artifacts = [artifact with { Content = publication with { Store = target with { PublicationId = "next" } } }]
        };
        var borrower = firstSnapshot with
        {
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "borrowed-publication" },
            KnowledgeSourceUid = fixture.Source.Uid,
            Artifacts = [artifact with { BorrowedPublication = true }]
        };
        var address = KnowledgeProjectionService.HistoryAddress(first)!.Value;
        Assert.AreEqual(address, KnowledgeProjectionService.HistoryAddress(successor));
        Assert.AreNotEqual(address, KnowledgeProjectionService.HistoryAddress(first with { CreatedBy = Guid.NewGuid() }));
        Assert.AreNotEqual(address, KnowledgeProjectionService.HistoryAddress(first with { LogicalScopeRef = ResourceScopeRef.Instance }));
        fixture.Store.Add(first);
        fixture.Store.Add(successor);
        fixture.Store.Add(firstSnapshot with { PublicationPartition = address });
        fixture.Store.Add(nextSnapshot with { PublicationPartition = address });
        fixture.Store.Add(borrower);
        fixture.Store.Add(fixture.Observed with
        {
            Metadata = new() { Name = address.Name },
            KnowledgeSourceUid = definition.Uid,
            ActiveSnapshotUid = nextSnapshot.Uid
        });
        fixture.Store.Add(fixture.Observed with
        {
            RetiredSnapshots = new Dictionary<Guid, DateTimeOffset> { [fixture.Snapshot.Uid] = clock.Now }
        });
        var (history, publications) = CreateHistory(fixture, clock, [definition], publication.Target);
        publications.Setup(p => p.RetireAsync(publication, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        clock.Now = clock.Now.AddHours(1).AddTicks(-1);
        await history.MaintainAsync(successor, default);
        publications.Verify(p => p.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()), Times.Never());

        clock.Now = clock.Now.AddTicks(1);
        await history.MaintainAsync(successor, default);
        var pending = (await fixture.Store.GetExactAsync<KnowledgeSnapshotObservedResource>(address, default))!.Value;
        CollectionAssert.Contains(pending.RetirementPendingSnapshots.ToArray(), firstSnapshot.Uid);
        await AssertWithheldAsync(KnowledgeSnapshotLifecycleState.Retiring);
        publications.Verify(p => p.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()), Times.Never());

        fixture.Store.Add(fixture.Observed with
        {
            RetiredSnapshots = new Dictionary<Guid, DateTimeOffset> { [fixture.Snapshot.Uid] = clock.Now, [borrower.Uid] = clock.Now }
        });
        await history.MaintainAsync(successor, default);
        await history.MaintainAsync(successor, default);
        publications.Verify(p => p.RetireAsync(publication, It.IsAny<CancellationToken>()), Times.Once());
        publications.Verify(p => p.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()), Times.Once());
        await AssertWithheldAsync(KnowledgeSnapshotLifecycleState.Retired);
        var current = (await projections.GetAsync(successor.Name, successor.Namespace, default)).Value;
        Assert.IsNotNull(current.Manifest);
        Assert.AreEqual(inline.ContentBase64, current.Manifest.Artifacts.Single().ContentBase64);

        async Task AssertWithheldAsync(KnowledgeSnapshotLifecycleState state)
        {
            var retained = (await projections.GetAsync(first.Name, first.Namespace, default)).Value;
            Assert.AreEqual(state, retained.OutputLifecycleState);
            Assert.IsNull(retained.Manifest);
            Assert.AreEqual(first.SnapshotName, retained.SnapshotName);
            Assert.AreEqual(first.Inputs.Single().AcquisitionUid, retained.Inputs.Single().AcquisitionUid);
            Assert.AreEqual(inline with { ContentBase64 = null }, retained.Inputs.Single().AcquiredArtifacts.Single());
            Assert.AreEqual(inline with { ContentBase64 = null }, retained.Inputs.Single().PreparedArtifacts.Single());
            Assert.DoesNotContain(inline.ContentBase64!, JsonSerializer.Serialize(retained), StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ReconciliationVisitsEveryProjectionPartitionAcrossBoundedSweeps()
    {
        var fixture = new Fixture(structured: true);
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var (definition, run) = CreateAutonomousProjection(fixture, clock);
        var artifact = fixture.Snapshot.Artifacts.Single();
        var reference = artifact.Content!;
        var (history, publications) = CreateHistory(fixture, clock, [definition], reference.Target);
        var retired = new HashSet<string>();
        publications.Setup(p => p.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoragePublicationReference item, CancellationToken _) => retired.Add(item.Store!.PublicationId));

        for (var index = 0; index < 33; index++)
        {
            var caller = Guid.NewGuid();
            AddSnapshot("old-" + index, caller, clock.Now);
            var active = AddSnapshot("latest-" + index, caller, clock.Now.AddMinutes(1));
            fixture.Store.Add(fixture.Observed with
            {
                Metadata = new() { Name = KnowledgeProjectionService.HistoryAddress(run with { CreatedBy = caller })!.Value.Name },
                KnowledgeSourceUid = definition.Uid,
                ActiveSnapshotUid = active.Uid,
                ActiveSnapshotName = active.Name
            });
        }

        clock.Now = clock.Now.AddHours(2);
        await history.ReconcileAsync(default);
        Assert.HasCount(32, retired);
        await history.ReconcileAsync(default);
        CollectionAssert.AreEquivalent(Enumerable.Range(0, 33).Select(index => "old-" + index).ToArray(), retired.ToArray());

        KnowledgeSnapshotResource AddSnapshot(string name, Guid caller, DateTimeOffset when)
        {
            var projection = run with
            {
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = "run-" + name },
                CreatedBy = caller,
                CreatedAt = when,
                CompletedAt = when,
                SnapshotName = name
            };
            var snapshot = fixture.Snapshot with
            {
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = name },
                PublishedAt = when,
                KnowledgeSourceUid = definition.Uid,
                PublicationPartition = KnowledgeProjectionService.HistoryAddress(projection),
                ProjectionId = projection.Name,
                ProjectionUid = projection.Uid,
                Artifacts = [artifact with { Content = reference with { Store = reference.Store! with { PublicationId = name } } }]
            };
            fixture.Store.Add(projection);
            fixture.Store.Add(snapshot);
            return snapshot;
        }
    }

    private static (ProjectionResource Definition, KnowledgeProjectionResource Run) CreateAutonomousProjection(Fixture fixture, HistoryClock clock)
    {
        var scope = ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId);
        var definition = new ProjectionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ProjectionKinds.Projection,
            ScopeRef = scope,
            Metadata = new() { Name = "inventory" },
            Uid = Guid.NewGuid(),
            Generation = 1,
            Definition = new() { DisplayName = "Inventory", Lifecycle = new() { KeepHistory = true, HistoryRetention = TimeSpan.FromHours(1) } },
            Composition = null!,
            Digest = "inventory-version"
        };
        fixture.Store.Add(definition);
        var artifact = fixture.Snapshot.Artifacts.Single();
        var publication = artifact.Content!;
        var target = publication.Store!;
        fixture.Store.Add(new StoreResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreResourceKinds.Store,
            ScopeRef = target.Address.ScopeRef,
            Metadata = new() { Name = target.Address.Name, Namespace = target.Address.Namespace },
            Uid = target.StoreUid,
            Definition = new("Projection output", publication.Target.Storage)
        });
        var first = new KnowledgeProjectionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeProjection,
            ScopeRef = scope,
            Metadata = new() { Name = "run-first" },
            Uid = Guid.NewGuid(),
            Projection = ProjectionManagementService.Reference(definition),
            DestinationEvidence = new(target.Address, target.StoreUid, null!, target.ModelRevisionUid, target.EntitySetUid, null!),
            OutputRetention = new() { KeepHistory = true, HistoryRetention = TimeSpan.FromHours(1) },
            KnowledgeSourceUid = definition.Uid,
            KnowledgeSourceName = definition.Name,
            KnowledgeSourceNamespace = definition.Namespace,
            KnowledgeSourceGeneration = definition.Generation,
            ProjectionFlow = fixture.Snapshot.ProjectionFlow,
            ProjectionFlowRunId = "flow-first",
            State = KnowledgeProjectionState.Succeeded,
            CorrelationId = "run-first",
            CreatedBy = fixture.Caller.PrincipalId,
            TenantId = fixture.Caller.TenantId,
            WorkspaceId = fixture.Caller.WorkspaceId,
            CreatedAt = clock.Now,
            CompletedAt = clock.Now,
            SnapshotName = "first-publication",
            Manifest = new() { Artifacts = [] }
        };
        return (definition, first);
    }

    private static KnowledgeSnapshotResource PublishSuccessor(Fixture fixture, ProjectionResource source,
        KnowledgeSnapshotResource previous, DateTimeOffset publishedAt)
    {
        var artifact = previous.Artifacts.Single();
        var latest = previous with
        {
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "snapshot-next" },
            PublishedAt = publishedAt,
            Artifacts = [artifact with { ArtifactId = "latest-document", Content = artifact.Content! with { Key = "latest-document" } }]
        };
        fixture.Store.Add(source);
        fixture.Store.Add(previous);
        fixture.Store.Add(latest);
        fixture.Store.Add(fixture.Observed with { ActiveSnapshotUid = latest.Uid, ActiveSnapshotName = latest.Name });
        return latest;
    }

    private static DataSourceAcquisitionResource Acquisition(Fixture fixture, DataSourceResource source,
        DateTimeOffset completedAt, StoragePublicationReference publication)
    {
        var acquisition = new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceAcquisition,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = publication.Key },
            ScopeRef = source.ScopeRef,
            DataSourceScopeRef = source.ScopeRef!.Value,
            DataSourceNamespace = source.Namespace,
            DataSourceName = source.Name,
            DataSourceUid = source.Uid,
            DataSourceGeneration = source.Generation,
            FlowRunId = publication.Key,
            State = DataSourceAcquisitionState.Succeeded,
            CorrelationId = publication.Key,
            RequestHash = "accepted",
            CreatedBy = fixture.Caller.PrincipalId,
            TenantId = fixture.Caller.TenantId,
            WorkspaceId = fixture.Caller.WorkspaceId,
            CreatedAt = completedAt,
            CompletedAt = completedAt,
            Publication = publication,
            Content = new(publication.Key, publication.Version, publication.Length, publication.Sha256, "retained-reference")
        };
        fixture.Store.Add(acquisition);
        return acquisition;
    }

    private static (SourceHistoryMaintenance History, Mock<IStoragePublicationGateway> Publications) CreateHistory(
        Fixture fixture, TimeProvider clock, IReadOnlyList<Resource> sources, StorageContentRequest validationTarget)
    {
        var scope = ResourceScopeRef.Workspace(fixture.Caller.WorkspaceId);
        var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Loose);
        foreach (var source in sources)
        {
            var identity = new ResourceAccessIdentity(source.Uid, source.ScopeRef!.Value, source.Namespace, source.Kind, source.Generation);
            access.Setup(p => p.EvaluateAsync(identity, scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
        }
        var flowRuns = new Mock<IFlowRepository>(MockBehavior.Loose);
        flowRuns.Setup(r => r.ListRecoverableRunsAsync(null, 200, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        var content = new Mock<IStorageContentGateway>(MockBehavior.Loose);
        content.Setup(p => p.ValidateAsync(validationTarget, It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        var publications = new Mock<IStoragePublicationGateway>(MockBehavior.Loose);
        return (new SourceHistoryMaintenance(fixture.Store, fixture.Context, fixture.Context, fixture.Authorization,
            access.Object, content.Object, publications.Object, clock, flowRuns.Object), publications);
    }

    private static async Task<KnowledgeSnapshotObservedResource> ObservedHistoryAsync(Fixture fixture) =>
        (await fixture.Store.GetExactAsync<KnowledgeSnapshotObservedResource>(
            new(fixture.Observed.ScopeRef!.Value, fixture.Observed.Namespace, fixture.Observed.Kind, fixture.Observed.Name), default))!.Value;

    private sealed class HistoryClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
