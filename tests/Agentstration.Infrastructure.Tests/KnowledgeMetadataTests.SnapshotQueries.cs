using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task DiscoveryFreezesOnlyAuthorizedMembersAcrossRestartAndRechecksEveryPage()
    {
        var f = new History();
        using var caller = f.Core.Push();
        var v = await f.Releases.PublishAsync("1.0.0");
        var access = f.Access(v);
        var store = f.Core.Store;
        for (var index = 0; index < 1001; index++)
            store.Add(f.Core.Snapshot with
            {
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = $"other-{index}" },
                KnowledgeSourceUid = Guid.NewGuid()
            });
        var mixed = f.Snapshot(v, "a");
        var visible = mixed.Artifacts[0];
        var hidden = mixed.Artifacts[1];
        var empty = visible with { Content = visible.Content! with { Store = visible.Content.Store! with { Members = [] } } };
        store.Add(mixed with { Artifacts = [visible, hidden, hidden with { ArtifactId = "summary", Contribution = new("derived", f.SourceUid) }] });
        store.Add(f.Snapshot(v, "b") with { Artifacts = [hidden] });
        store.Add(f.Snapshot(v, "c") with { Artifacts = [empty] });
        store.Add(f.Snapshot(v, "private") with
        {
            PublicationPartition = new(f.Scope, mixed.Namespace,
            KnowledgeResourceKinds.KnowledgeSnapshotObservedState, f.Core.Observed.Name),
            PublishedBy = Guid.NewGuid()
        });
        f.Denied.Add("other");
        var day = mixed.PublishedAt;
        var reader = f.Reader();
        // Acquisition was on the 16th. Only publication on the 17th matches this history search.
        Assert.IsEmpty((await reader.ListAsync(access, new(day.AddDays(-2), day), default)).Items);
        var first = await reader.ListAsync(access, new(day, day.AddDays(1), 1), default);
        Assert.IsNotNull(first.NextCursor);
        Assert.IsNotNull(first.CursorExpiresAt);
        Assert.AreEqual("a", first.Items.Single().SnapshotId);
        Assert.AreEqual("json", first.Items.Single().Members.Single().Contribution.BindingName);
        var json = JsonSerializer.Serialize(first.Items);
        foreach (var hiddenValue in new[] { "other", "summary", "private", "publication-a", "mapping", "digest", "document-1" })
            Assert.IsFalse(json.Contains(hiddenValue, StringComparison.Ordinal));
        var continuation = new KnowledgeSnapshotListRequest(Cursor: first.NextCursor);
        store.Add(f.Snapshot(v, "aa"));
        var resumed = f.Reader();
        var second = await resumed.ListAsync(access, continuation, default);
        Assert.AreEqual("c", second.Items.Single().SnapshotId);
        Assert.IsNull(second.NextCursor);
        Assert.IsNull(second.CursorExpiresAt);
        Assert.IsEmpty((await resumed.ResolveAsync(access, "c", null, default)).Publication.Members);
        var current = await resumed.ListAsync(access, new(), default);
        CollectionAssert.AreEqual(new[] { "a", "aa", "c" }, current.Items.Select(item => item.SnapshotId).ToArray());
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() =>
            resumed.ListAsync(access with { AuthorizationKey = "other-agent" }, continuation, default));
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() =>
            resumed.ListAsync(access, continuation with { PublishedFrom = day.AddDays(-1) }, default));
        f.Core.Authorization.Denied.Add(AuthorizationPermissions.RunsRead);
        await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => resumed.ListAsync(access, continuation, default));
        Assert.AreEqual("c", (await resumed.ResolveAsync(access, "c", null, default)).Snapshot.Name);
        f.Core.Authorization.Denied.Clear();
        f.Denied.Add("json");
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() => resumed.ListAsync(access, continuation, default));
        var nothing = await resumed.ListAsync(access, new(PageSize: 1), default);
        Assert.IsEmpty(nothing.Items);
        Assert.IsNull(nothing.NextCursor);
        f.Denied.Remove("json");
        f.Clock.Advance(TimeSpan.FromMinutes(5));
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() => resumed.ListAsync(access, continuation, default));
        Assert.AreEqual(0, f.Core.Resolver.Calls);
        Assert.IsEmpty(f.Core.Publications.Reads);
        Assert.IsEmpty(f.Core.Documents.Inspections);
        Assert.IsEmpty(f.Core.Documents.Queries);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task RetainedHeadsAndHistoricalReadsAreIndependentPerMajorAndRequireExactProduction()
    {
        var f = new History();
        using var caller = f.Core.Push();
        var v1 = await f.Releases.PublishAsync("1.0.0");
        var v11 = await f.Releases.PublishAsync("1.1.0", sort: true);
        var v2 = await f.Releases.PublishAsync("2.0.0");
        var old = f.Snapshot(v1, "original");
        var refreshed = f.Snapshot(v11, "updated");
        var successor = f.Snapshot(v2, "successor");
        var store = f.Core.Store;
        store.Add(old);
        store.Add(refreshed);
        store.Add(successor);
        store.Add(f.Snapshot(v1, "unverified") with { KnowledgeVersion = null });
        store.Add(f.Snapshot(v1, "wrong-version") with { ProducingVersion = v11.Version });
        store.Add(f.Snapshot(v1, "other-knowledge") with { KnowledgeUid = Guid.NewGuid() });
        var observed = f.Core.Observed with
        {
            ActiveSnapshotName = successor.Name,
            ActiveSnapshotUid = successor.Uid,
            KnowledgeHeads = new Dictionary<string, KnowledgeSnapshotHead>
            {
                [KnowledgeSnapshotQueryService.HeadKey(v1.KnowledgeUid, 1)] = new(refreshed.Name, refreshed.Uid),
                [KnowledgeSnapshotQueryService.HeadKey(v2.KnowledgeUid, 2)] = new(successor.Name, successor.Uid)
            }
        };
        store.Add(observed);
        var reader = f.Reader();
        var a = f.Access(v1, "json");
        var b = f.Access(v11, "json");
        var c = f.Access(v2, "json");
        Assert.AreEqual("1.1.0", (await reader.ResolveAsync(a, null, null, default)).ProducingVersion);
        Assert.AreEqual("1.0.0", (await reader.ResolveAsync(b, old.Name, null, default)).ProducingVersion);
        Assert.AreEqual("2.0.0", (await reader.ResolveAsync(c, null, null, default)).ProducingVersion);
        Assert.HasCount(2, (await reader.ListAsync(a, new(), default)).Items);
        foreach (var id in new[] { successor.Name, "unverified", "wrong-version", "other-knowledge", "missing" })
            await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() => reader.ResolveAsync(a, id, null, default));
        var owner = await f.Definitions.GetAsync(v1.Knowledge, default);
        var historical = await f.Definitions.SetMajorStateAsync(v1.Knowledge, 1, KnowledgeMajorState.Historical, owner.ETag, default);
        Assert.AreEqual(refreshed.Uid, (await reader.ResolveAsync(a, null, null, default)).Snapshot.Uid);
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            f.Definitions.RequireReleaseAsync(a.Version, f.Scope, true, default));
        store.Add(observed with { RetiredSnapshots = new Dictionary<Guid, DateTimeOffset> { [refreshed.Uid] = f.Clock.GetUtcNow() } });
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() => reader.ResolveAsync(a, null, null, default));
        Assert.AreEqual(old.Name, (await reader.ListAsync(b, new(), default)).Items.Single().SnapshotId);
        await f.Definitions.SetMajorStateAsync(v1.Knowledge, 1, KnowledgeMajorState.Retired, historical.ETag, default);
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() => reader.ResolveAsync(b, old.Name, null, default));
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() => reader.ListAsync(a, new(), default));
        Assert.AreEqual(successor.Uid, (await reader.ResolveAsync(c, null, null, default)).Snapshot.Uid);
        Assert.AreEqual(v2.Uid, (await f.Definitions.RequireReleaseAsync(c.Version, f.Scope, true, default)).Uid);
        Assert.IsNotNull(await store.GetExactAsync<KnowledgeSnapshotResource>(new(f.Scope, old.Namespace, old.Kind, old.Name), default));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ADirectArtifactRequiresAUniquePreparedInputAndTheExactSealedPublication()
    {
        var f = new History();
        using var caller = f.Core.Push();
        var v = await f.Releases.PublishAsync("1.0.0");
        var snapshot = f.Snapshot(v, "direct");
        var access = f.Access(v);
        var reader = f.Reader();
        f.Core.Store.Add(snapshot);
        var ambiguous = await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() =>
            reader.ResolveAsync(access, snapshot.Name, null, default));
        Assert.AreEqual("knowledge_documents_selection_required", ambiguous.Code);
        var item = snapshot.Artifacts[0];
        var read = await reader.ResolveAsync(access, snapshot.Name, item.ArtifactId, default);
        Assert.AreEqual("publication-a", read.Publication.PublicationId);
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() =>
            reader.ResolveAsync(f.Access(v, "other"), snapshot.Name, item.ArtifactId, default));
        var other = snapshot.ProjectionInputs[1];
        var duplicate = other with { DataSourceUid = Guid.NewGuid(), PreparedArtifacts = snapshot.ProjectionInputs[0].PreparedArtifacts };
        f.Core.Store.Add(f.Snapshot(v, "combined") with { ProjectionInputs = [snapshot.ProjectionInputs[0], duplicate] });
        await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() => reader.ResolveAsync(access, "combined", item.ArtifactId, default));
        foreach (var rejected in new[]
        {
            item with { Contribution = new("derived", f.SourceUid) },
            item with { Contribution = new("other", f.SourceUid) },
            item with { PreparedArtifactId = "missing" },
            item with { Content = item.Content! with { Store = snapshot.Artifacts[1].Content!.Store } }
        })
        {
            var candidate = f.Snapshot(v, "excluded") with { Artifacts = [rejected] };
            f.Core.Store.Add(candidate);
            await Assert.ThrowsExactlyAsync<KnowledgeSnapshotException>(() => reader.ResolveAsync(access, candidate.Name, null, default));
        }
        Assert.IsEmpty(f.Core.Publications.Reads);
        Assert.AreEqual(0, f.Core.Resolver.Calls);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task HistoryDoesNotRetireTheCurrentSnapshotOfAnotherMajor()
    {
        var fixture = new Fixture();
        using var requestScope = fixture.Push();
        var clock = new HistoryClock();
        var source = fixture.Source with { Definition = fixture.Source.Definition with { Lifecycle = new() } };
        var first = fixture.Snapshot with { PublishedAt = clock.Now.AddHours(-1) };
        var next = PublishSuccessor(fixture, source, first, clock.Now);
        var knowledge = Guid.NewGuid();
        var state = await ObservedHistoryAsync(fixture);
        var heads = new Dictionary<string, KnowledgeSnapshotHead>
        {
            [KnowledgeSnapshotQueryService.HeadKey(knowledge, 1)] = new(first.Name, first.Uid),
            [KnowledgeSnapshotQueryService.HeadKey(knowledge, 2)] = new(next.Name, next.Uid)
        };
        fixture.Store.Add(state with { KnowledgeHeads = heads });
        var publication = first.Artifacts.Single().Content!;
        var (history, publications) = CreateHistory(fixture, clock, [source], publication.Target);
        publications.Setup(port => port.RetireAsync(publication, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await history.MaintainAsync(source, default);
        Assert.IsEmpty((await ObservedHistoryAsync(fixture)).RetiredSnapshots);
        publications.Verify(port => port.RetireAsync(It.IsAny<StoragePublicationReference>(), It.IsAny<CancellationToken>()), Times.Never());
        fixture.Store.Add(state);
        await history.MaintainAsync(source, default);
        Assert.IsTrue((await ObservedHistoryAsync(fixture)).RetiredSnapshots.ContainsKey(first.Uid));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ProjectionRetainsItsExactReleaseAndRejectsHistoricalFeedingBeforeAcquisition()
    {
        var f = new History();
        using var caller = f.Core.Push();
        var v = await f.Releases.PublishAsync("1.0.0");
        var access = f.Access(v, "json");
        var artifact = f.Core.Snapshot.Artifacts[0];
        var input = Input("json", artifact.ArtifactId, f.Scope) with { DataSourceName = "news", DataSourceUid = f.SourceUid };
        var dependency = Dependency(input);
        var binding = new KnowledgeDataSourceBinding { Name = "json", DataSource = new("news", f.Scope) };
        var flow = new ResolvedKnowledgeFlowBinding("knowledge-projection-builtin", ResourceNamespace.Default,
            "1.0.0", false, JsonSerializer.SerializeToElement(new { type = "object" }),
            KnowledgeBuiltinSchemas.ArtifactManifestOutput, KnowledgeFlowContracts.Projection)
        { ScopeRef = f.Scope };
        var source = f.Core.Source with
        {
            Definition = f.Core.Source.Definition with
            {
                KnowledgeVersion = access.Version,
                DataSources = [binding],
                ProjectionFlow = new() { Name = flow.Name, ScopeRef = f.Scope }
            },
            Composition = new() { ProjectionFlow = flow, DataSources = [dependency], DependencyHash = "pinned" }
        };
        f.Core.Store.Add(source);
        var inputs = new Mock<IKnowledgeProjectionInputResolver>();
        inputs.Setup(port => port.ResolveForProjectionAsync(f.Scope, source.Namespace, binding, dependency,
            null, It.IsAny<string>(), It.IsAny<string>(), null, default)).ReturnsAsync(input);
        var gateway = new Mock<IKnowledgeProjectionFlowGateway>();
        gateway.Setup(port => port.ExecuteAsync(It.IsAny<KnowledgeProjectionFlowRunRequest>(), default))
            .ReturnsAsync((KnowledgeProjectionFlowRunRequest request, CancellationToken _) =>
                new KnowledgeProjectionFlowRunResult(request.RunId, KnowledgeProjectionState.Succeeded,
                    JsonSerializer.SerializeToElement(new
                    {
                        artifacts = new[] { new { artifactId = artifact.ArtifactId, kind = "durable", disposition = "publishable" } }
                    }), null, null, f.Clock.GetUtcNow()));
        var artifacts = new Mock<IKnowledgeSnapshotArtifactResolver>(MockBehavior.Strict);
        artifacts.Setup(port => port.ResolveAsync(f.Core.Caller.WorkspaceId,
                It.Is<IReadOnlyList<string>>(ids => ids.Count == 1 && ids[0] == artifact.ArtifactId), default))
            .ReturnsAsync([new(artifact.ArtifactId, artifact.ProducerFlowRunId, artifact.ProducerFlowStepId,
                artifact.StorageFlowRunId, artifact.MediaType, artifact.Length, artifact.Sha256, artifact.Provenance)
                { Content = artifact.Content }]);
        var projections = new KnowledgeProjectionService(f.Core.Store, f, f.Core.Context, f.Core.Context,
            f.Core.Authorization, f.Core.Sources, Mock.Of<IKnowledgeFlowResolver>(), inputs.Object, gateway.Object, null!,
            artifacts.Object, new Audit(), f.Clock, null!, knowledgeDefinitions: f.Definitions);
        var run = await projections.StartAsync(f.Core.Id, new() { IdempotencyKey = "produce" }, default);
        var first = await f.Reader().ResolveAsync(access, null, null, default);
        Assert.AreEqual(run.Value.Uid, first.Snapshot.ProjectionUid);
        Assert.AreEqual(access.Version, first.Snapshot.KnowledgeVersion);
        Assert.AreEqual(v.Version, first.ProducingVersion);
        Assert.AreEqual(v.KnowledgeUid, first.Snapshot.KnowledgeUid);
        Assert.AreEqual(artifact.Content!.Store!.PublicationId, first.Publication.PublicationId);

        var inline = input.AcquiredArtifacts.Single() with { Kind = KnowledgeArtifactKind.Inline, ContentBase64 = "W10=" };
        var runWithInline = run.Value with { Inputs = [input with { PreparedArtifacts = [inline] }] };
        Assert.AreEqual("json", KnowledgeContributions.ForPublication(source.Uid, runWithInline, inline).BindingName);
        Assert.AreEqual("derived", KnowledgeContributions.ForPublication(source.Uid, runWithInline,
            inline with { ContentBase64 = "W3t9XQ==" }).BindingName);
        var owner = await f.Definitions.GetAsync(v.Knowledge, default);
        await f.Definitions.SetMajorStateAsync(v.Knowledge, 1, KnowledgeMajorState.Historical, owner.ETag, default);
        var failure = await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            projections.StartAsync(f.Core.Id, new() { IdempotencyKey = "refresh" }, default));
        Assert.AreEqual("knowledge_feed_unavailable", failure.Code);
        inputs.Verify(port => port.ResolveForProjectionAsync(f.Scope, source.Namespace, binding, dependency,
            null, It.IsAny<string>(), It.IsAny<string>(), null, default), Times.Once());
        Assert.AreEqual(first.Snapshot.Uid, (await f.Reader().ResolveAsync(access, null, null, default)).Snapshot.Uid);
    }

    private sealed class History : IResourceScopeOperations
    {
        public Fixture Core { get; } = new(artifacts: 2, structured: true);
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 11, 18, 0, 0, 0, TimeSpan.Zero));
        public ResourceScopeRef Scope => Core.Source.ScopeRef!.Value;
        public Guid SourceUid { get; } = Guid.NewGuid();
        public KnowledgeDefinitionService Definitions { get; }
        public KnowledgeReleaseFixture Releases { get; }
        public HashSet<string> Denied { get; } = [];
        private readonly Mock<IKnowledgeProjectionInputResolver> inputs = new(MockBehavior.Strict);
        private readonly EphemeralDataProtectionProvider keys = new();
        private readonly string[] bindings = ["json", "other", "derived"];

        public History()
        {
            var policy = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
            policy.Setup(p => p.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), Scope, ResourceAccessAction.Use, default))
                .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
            Definitions = new(Core.Store, this, policy.Object, Clock);
            Releases = new(Core.Store, Definitions, new(Scope, Core.Source.Namespace, KnowledgeKinds.Knowledge, "articles"),
                Core.Source.Name, Core.Source.Uid, "news", SourceUid, bindings);
            inputs.Setup(i => i.AuthorizeDeliveryAsync(Scope, It.IsAny<KnowledgeProjectionInputEvidence>(), default))
                .Returns((ResourceScopeRef _, KnowledgeProjectionInputEvidence input, CancellationToken _) =>
                    Denied.Contains(input.BindingName) ? throw new KnowledgeProjectionException("access_denied", "Denied.") : Task.CompletedTask);
        }

        public KnowledgeSnapshotQueryService Reader() => new(Definitions, Core.Sources, Core.Snapshots, inputs.Object,
            Core.Store, Core.Context, Core.Context, Core.Authorization, new KnowledgeAccessTokenProtector(keys), Clock);

        public KnowledgeSnapshotAccess Access(KnowledgeVersionResource release, params string[] selected) =>
            new(KnowledgeDefinitionService.Reference(release), Core.Id, Core.Source.Uid,
                (selected.Length == 0 ? bindings : selected).Select(name => new KnowledgeContributionSelection(name, SourceUid)).ToArray(), "agent");

        public KnowledgeSnapshotResource Snapshot(KnowledgeVersionResource release, string name)
        {
            var day = new DateTimeOffset(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
            return Core.Snapshot with
            {
                Metadata = new() { Name = name },
                Uid = Guid.NewGuid(),
                PublishedAt = day,
                KnowledgeVersion = KnowledgeDefinitionService.Reference(release),
                KnowledgeUid = release.KnowledgeUid,
                ProducingVersion = release.Version,
                ProjectionInputs = Core.Snapshot.Artifacts.Select((artifact, i) => new KnowledgeProjectionInputEvidence
                {
                    BindingName = bindings[i],
                    DataSourceUid = SourceUid,
                    DataSourceName = "news",
                    DataSourceGeneration = 1,
                    DataSourceScopeRef = Scope,
                    DataSourceNamespace = Core.Source.Namespace,
                    AcquisitionUid = Guid.NewGuid(),
                    AcquisitionId = $"acquisition-{i}",
                    AcquiredAt = day.AddDays(-1),
                    AcquisitionFlowRunId = "flow",
                    PreparedArtifacts = [new() { ArtifactId = $"prepared-{i}", Disposition = KnowledgeArtifactDisposition.Publishable,
                        Kind = KnowledgeArtifactKind.Durable }]
                }).ToArray(),
                Artifacts = Core.Snapshot.Artifacts.Select((artifact, i) => artifact with
                {
                    PreparedArtifactId = $"prepared-{i}",
                    Contribution = new(bindings[i], SourceUid),
                    Content = artifact.Content! with { Key = artifact.Content.Store!.PublicationId }
                }).ToArray()
            };
        }

        public Task<T> WriteAsync<T>(Resource resource, ResourceScopeRef scopeRef, string permission,
            Func<CancellationToken, Task<T>> operation, CancellationToken ct) => operation(ct);
        public Task<T> WriteAsync<T>(string kind, ResourceScopeRef scopeRef, string permission,
            Func<CancellationToken, Task<T>> operation, CancellationToken ct) => operation(ct);
        public ResourceScopeRef DefaultScopeRef(string kind) => Scope;
        public ResourceScopeRef TargetScopeRef(ResourceScopeKind kind) => throw new NotSupportedException();
        public Task<IReadOnlyList<ResourceScopeTarget>> ListTargetsAsync(string kind, string permission,
            CancellationToken ct) => throw new NotSupportedException();
    }
}
