using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.DataSources;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Security.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Microsoft.AspNetCore.DataProtection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class DataSourceNamedQueryTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task PublishedQueryToolExplainsWhenNoRetainedAcquisitionIsAvailable()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var acquisition = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        var draft = await fixture.CreateQueryAsync();
        await fixture.PublishAsync(draft, "1.0.0");
        fixture.Retire(acquisition);

        var error = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => fixture.InvokeToolAsync(draft.Value));

        Assert.AreEqual("data_source_document_acquisition_unavailable", error.Code);
        StringAssert.Contains(error.Message, "No retained acquisition is available for this Query.");
        fixture.Store.Verify(port => port.QueryAsync(It.IsAny<StoreMaterializationReference>(),
            It.IsAny<StorageResolutionContext>(), It.IsAny<StorageDocumentQuery>(), default, null), Times.Never());
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task DynamicReferenceFollowsPublicationOrderAndExactReferenceIgnoresDraftEdits()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        var draft = await fixture.CreateQueryAsync();
        var first = await fixture.PublishAsync(draft, "9.0.0");
        var dynamicReference = fixture.Reference(draft.Value);
        var exactReference = dynamicReference with { Version = first.Version };
        var edited = await fixture.EditQueryAsync(draft);

        Assert.AreEqual(first.Uid, (await fixture.Queries.ResolveAsync(dynamicReference, default)).Uid);
        var latest = await fixture.PublishAsync(edited, "1.0.0");

        Assert.IsGreaterThan(first.PublishedAt, latest.PublishedAt);
        Assert.AreEqual(first.ContractDigest, latest.ContractDigest);
        Assert.AreEqual(latest.Uid, (await fixture.Queries.ResolveAsync(dynamicReference, default)).Uid);
        var exact = await fixture.Queries.ResolveAsync(exactReference, default);
        Assert.AreEqual(first.Uid, exact.Uid);
        Assert.AreEqual("dataset eq 'alpha'", exact.Definition.Query.GetProperty("$filter").GetString());
        var error = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => fixture.PublishAsync(edited, first.Version));
        Assert.AreEqual("data_source_query_version_immutable", error.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueryRelaysCheckTheLatestContractAcrossPagesAndPreserveExactPins(bool changeContract)
    {
        var fixture = Fixture.WithPagedInventory();
        using var caller = fixture.Enter();
        var acquisition = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        fixture.ReturnPage(acquisition, "alpha");
        var draft = await fixture.CreateQueryAsync();
        var owner = draft.Value.ScopeRef!.Value;
        var reference = fixture.Reference(draft.Value);
        var first = await fixture.PublishAsync(draft, "9.0.0");
        var exact = reference with { Version = first.Version };
        var dynamicId = await AddRelayAsync("dynamic", reference);
        var exactId = await AddRelayAsync("exact", exact);
        // A ends up on the first page, while B follows 999 publications of another Query.
        await AddOtherVersionsAsync(fixture, first, 999);
        var edited = changeContract
            ? await fixture.Queries.UpdateAsync(owner, draft.Value.Namespace, draft.Value.Name,
                draft.Value.Definition with { Query = Json("""{"$select":"dataset"}""") }, draft.ETag, default)
            : await fixture.EditQueryAsync(draft);
        var latest = await fixture.PublishAsync(edited, "1.0.0");
        Assert.IsGreaterThan(first.PublishedAt, latest.PublishedAt);
        Assert.AreEqual(changeContract, first.ContractDigest != latest.ContractDigest);

        const string kind = DataSourceResourceKinds.DataSourceQueryVersion;
        var page = await fixture.Resources.ListExactAsync<DataSourceQueryVersionResource>(owner, kind, 0, 1001, default);
        Assert.HasCount(1000, page);
        Assert.IsTrue(page.Any(row => row.Value.Uid == first.Uid));
        var tail = await fixture.Resources.ListExactAsync<DataSourceQueryVersionResource>(owner, kind, page.Count, 1000, default);
        Assert.AreEqual(latest.Uid, tail.Single().Value.Uid);

        var identities = new Mock<IResourceIdentityCatalog>(MockBehavior.Loose);
        identities.Setup(port => port.GetIdentityByUidAsync(edited.Value.Uid, It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceIdentitySnapshot(
            edited.Value.Uid, owner, edited.Value.Namespace, edited.Value.Kind, edited.Value.Name, edited.Value.Generation, null, edited.ETag));
        var contributor = new DataSourceSystemGraphContributor(fixture.Resources, identities.Object, fixture.Queries);
        var graph = await contributor.ReadAsync(owner, default).ToArrayAsync();
        var links = graph.SelectMany(item => item.Relations).Where(edge => edge.SourceField == "definition.bindings/query").ToArray();
        var selected = links.Single(edge => edge.Source == dynamicId);
        Assert.AreEqual("latest-published-at", selected.Resolution);
        Assert.AreEqual(changeContract ? "contract-mismatch" : "compatible-dynamic-no-republication", selected.Assessment);
        Assert.AreEqual(latest.Version, selected.SelectedPublication);
        Assert.AreEqual(SystemGraphIds.Publication(reference.QueryUid, latest.Version), selected.Target);
        Assert.AreEqual(latest.Uid, graph.SelectMany(item => item.Nodes).Single(node => node.Id == selected.Target).Evidence!.PublicationUid);
        var pinned = links.Single(edge => edge.Source == exactId);
        Assert.AreEqual("exact-publication", pinned.Resolution);
        Assert.AreEqual("fixed-publication", pinned.Assessment);
        Assert.AreEqual(first.Version, pinned.SelectedPublication);
        Assert.AreEqual(SystemGraphIds.Publication(reference.QueryUid, first.Version), pinned.Target);

        if (changeContract)
        {
            var error = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
                fixture.Queries.ExecuteAsync(reference, new(), first.ContractDigest, null, default));
            Assert.AreEqual("data_source_query_contract_mismatch", error.Code);
        }
        else
        {
            var beta = fixture.Retain("beta", DateTimeOffset.UnixEpoch.AddSeconds(1));
            fixture.ReturnPage(beta, "beta");
            var current = await fixture.Queries.ExecuteAsync(reference, new(), first.ContractDigest, null, default);
            Assert.AreEqual(latest.Uid, current.QueryVersionUid);
            Assert.AreEqual(beta.Uid, current.Result.AcquisitionUid);
        }
        var pinnedLatest = await fixture.Queries.ResolveAsync(reference with { Version = latest.Version }, default);
        Assert.AreEqual(latest.Uid, pinnedLatest.Uid);
        var result = await fixture.Queries.ExecuteAsync(exact, new(), first.ContractDigest, new(acquisition.Name, acquisition.Uid), default);
        Assert.AreEqual(first.Uid, result.QueryVersionUid);
        Assert.AreEqual(acquisition.Uid, result.Result.AcquisitionUid);
        fixture.Store.Verify(port => port.QueryAsync(It.IsAny<StoreMaterializationReference>(),
            It.IsAny<StorageResolutionContext>(), It.IsAny<StorageDocumentQuery>(), default, null), Times.Exactly(changeContract ? 1 : 2));

        async Task<string> AddRelayAsync(string name, DataSourceQueryReference binding)
        {
            var relay = await fixture.Resources.CreateImmutableAsync(new ToolDefinitionVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ToolResourceKinds.ToolDefinitionVersion,
                ScopeRef = owner,
                Metadata = new()
                {
                    Name = name + ".v1.0.0",
                    Annotations = new Dictionary<string, string> { ["agentstration.io/query-uid"] = binding.QueryUid.ToString("D") }
                },
                DefinitionUid = Guid.NewGuid(),
                DefinitionName = name,
                PublishedAt = first.PublishedAt,
                Definition = new RelayToolDefinitionProperties
                {
                    DisplayName = name,
                    Version = "1.0.0",
                    Target = new() { Name = "query-reader", ScopeRef = owner, Generation = 1, Uid = Guid.NewGuid() },
                    Bindings =
                    [
                        new LiteralToolArgumentBinding { Path = "/query", Value = JsonSerializer.SerializeToElement(binding, JsonSerializerOptions.Web) },
                        new LiteralToolArgumentBinding { Path = "/contract", Value = JsonSerializer.SerializeToElement(first.ContractDigest) }
                    ]
                }
            }, default);
            return SystemGraphIds.Publication(relay.Value.DefinitionUid, relay.Value.Definition.Version);
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task QueryVersionInventoryChecksTheLimitBeforeFilteringByQuery()
    {
        var fixture = Fixture.WithPagedInventory();
        using var caller = fixture.Enter();
        fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        var draft = await fixture.CreateQueryAsync();
        var reference = fixture.Reference(draft.Value);
        var first = await fixture.PublishAsync(draft, "1.0.0");
        await AddOtherVersionsAsync(fixture, first, 9999);
        Assert.AreEqual(first.Uid, (await fixture.Queries.ResolveAsync(reference, default)).Uid);

        await AddOtherVersionsAsync(fixture, first, 1, start: 10000);
        var error = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            fixture.Queries.ResolveAsync(reference, default));
        Assert.AreEqual("data_source_query_inventory_limit", error.Code);
        var pinned = await fixture.Queries.ResolveAsync(reference with { Version = first.Version }, default);
        Assert.AreEqual(first.Uid, pinned.Uid);
    }

    private static async Task AddOtherVersionsAsync(Fixture fixture, DataSourceQueryVersionResource first, int count, int start = 1)
    {
        var other = Guid.NewGuid();
        for (var index = start; index < start + count; index++)
        {
            var label = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await fixture.Resources.CreateImmutableAsync(first with
            {
                Uid = Guid.NewGuid(),
                QueryUid = other,
                QueryName = "other",
                Version = label,
                Metadata = new() { Name = "other-" + label, Namespace = new("aaa") }
            }, default);
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ContinuationPinsTheQueryVersionAndAcquisitionWhileNewRequestsFollowLatest()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var alpha = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        fixture.ReturnPage(alpha, "alpha", next: "provider-next");
        fixture.ReturnPage(alpha, "alpha", cursor: "provider-next");
        var draft = await fixture.CreateQueryAsync();
        var first = await fixture.PublishAsync(draft, "A");
        var reference = fixture.Reference(draft.Value);
        var firstPage = await fixture.Queries.ExecuteAsync(reference, new(), null, null, default);
        Assert.IsNotNull(firstPage.NextCursor);
        Assert.IsNull(firstPage.Result.NextCursor);
        Assert.IsNull(firstPage.Result.Page.Cursor);

        var edited = await fixture.EditQueryAsync(draft);
        var latest = await fixture.PublishAsync(edited, "B");
        var beta = fixture.Retain("beta", DateTimeOffset.UnixEpoch.AddSeconds(1));
        fixture.ReturnPage(beta, "beta");

        var continued = await fixture.Queries.ExecuteAsync(reference, new() { Cursor = firstPage.NextCursor }, null, null, default);
        Assert.AreEqual(first.Uid, continued.QueryVersionUid);
        Assert.AreEqual("A", continued.Query.Version);
        Assert.AreEqual(alpha.Uid, continued.Result.AcquisitionUid);
        Assert.AreEqual("alpha", continued.Result.Page.Documents.Single().Value.GetProperty("dataset").GetString());
        Assert.IsNull(continued.NextCursor);

        var fresh = await fixture.Queries.ExecuteAsync(reference, new(), null, null, default);
        Assert.AreEqual(latest.Uid, fresh.QueryVersionUid);
        Assert.AreEqual("B", fresh.Query.Version);
        Assert.AreEqual(beta.Uid, fresh.Result.AcquisitionUid);
        Assert.AreEqual("beta", fresh.Result.Page.Documents.Single().Value.GetProperty("dataset").GetString());
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ContinuationRejectsTamperingOrExtraParametersBeforeRequestingAnotherPage(bool supplyPageSize)
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var alpha = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        fixture.ReturnPage(alpha, "alpha", next: "provider-next");
        var draft = await fixture.CreateQueryAsync();
        await fixture.PublishAsync(draft, "A");
        var reference = fixture.Reference(draft.Value);
        var firstPage = await fixture.Queries.ExecuteAsync(reference, new(), null, null, default);
        Assert.IsNotNull(firstPage.NextCursor);
        var request = supplyPageSize ? new DataSourceQueryExecutionRequest { Cursor = firstPage.NextCursor, PageSize = 1 }
            : new DataSourceQueryExecutionRequest { Cursor = "broken" };

        var error = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            fixture.Queries.ExecuteAsync(reference, request, null, null, default));

        Assert.AreEqual("data_source_query_cursor_invalid", error.Code);
        fixture.Store.Verify(port => port.QueryAsync(It.IsAny<StoreMaterializationReference>(),
            It.IsAny<StorageResolutionContext>(), It.IsAny<StorageDocumentQuery>(), default, null), Times.Once());
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RequiredContextCannotReuseAnExpiredAcquisitionThroughAPinOrCursor(bool cursor)
    {
        var fixture = new Fixture(new() { TimeToLive = TimeSpan.FromDays(1), KeepHistory = true });
        using var caller = fixture.Enter();
        var alpha = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        fixture.ReturnPage(alpha, "alpha", next: "provider-next");
        var draft = await fixture.CreateQueryAsync();
        await fixture.PublishAsync(draft, "A");
        var reference = fixture.Reference(draft.Value);

        // A regular query may still read history. The context must respect expiry even
        // when an exact reference or a valid continuation identifies that same input.
        var history = await fixture.Queries.ExecuteAsync(reference, new(), null, null, default);
        Assert.IsNotNull(history.NextCursor);
        var request = new DataSourceQueryExecutionRequest { Cursor = cursor ? history.NextCursor : null };
        var pin = cursor ? null : new DataSourceQueryAcquisitionPin(alpha.Name, alpha.Uid);
        var failure = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            fixture.Queries.ExecuteAsync(reference, request, null, pin, false, Guid.NewGuid(), default));
        Assert.AreEqual("data_source_document_acquisition_unavailable", failure.Code);
        fixture.Store.Verify(port => port.QueryAsync(It.IsAny<StoreMaterializationReference>(),
            It.IsAny<StorageResolutionContext>(), It.IsAny<StorageDocumentQuery>(), default, null), Times.Once());
    }

    private sealed class Fixture
    {
        private readonly CurrentRequestContext context = new();
        private readonly RequestContext caller = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        private readonly StorageQueryProfilePin profile = new("odata/4.01", "1.0", "odata-options+json", "retained-model");
        private readonly JsonElement schema = Json("""{"type":"object","properties":{"dataset":{"type":"string"}}}""");
        private readonly DataSourceResource source;
        private readonly MemoryResourceStore store;
        private readonly StorageResolutionContext consumer;
        private readonly StoreReference destination;
        private readonly Guid entitySet = Guid.NewGuid();
        private readonly ResourceScopeRef owner;

        public Fixture(DataSourceAcquisitionPolicy? policy = null) : this(policy, false) { }
        public static Fixture WithPagedInventory() => new(null, true);

        private Fixture(DataSourceAcquisitionPolicy? policy, bool capInventory)
        {
            owner = ResourceScopeRef.Workspace(caller.WorkspaceId);
            store = new(context, maximumPageSize: capInventory ? 1000 : int.MaxValue);
            source = new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSource,
                Metadata = new() { Name = "datasets" },
                ScopeRef = owner,
                Uid = Guid.NewGuid(),
                Generation = 1,
                Definition = new()
                {
                    DisplayName = "Datasets",
                    Dataset = policy is null ? null : new(null, new(), null!) { Lifecycle = policy }
                }
            };
            store.Add(source);
            consumer = new(owner, source.Address);
            destination = new(new(owner, ResourceNamespace.Default, "Store", "retained-datasets"), Guid.NewGuid(), Guid.NewGuid());
            var scope = new Mock<IResourceScopeResolver>(MockBehavior.Loose);
            scope.Setup(port => port.ResolveAsync(owner, default))
                .ReturnsAsync(new ResolvedResourceScope(new(1, owner, ResourceScopeKind.Workspace, caller.WorkspaceId.ToString(), null), []));
            var authorization = new Mock<IAuthorizationService>(MockBehavior.Loose);
            foreach (var permission in new[] { AuthorizationPermissions.ResourcesWrite, AuthorizationPermissions.ResourcesRead,
                AuthorizationPermissions.RunsRead, AuthorizationPermissions.RunsExecute })
                authorization.Setup(port => port.EnsurePermissionAsync(caller, permission, default)).Returns(Task.CompletedTask);
            var audit = new Mock<ISecurityAuditWriter>(MockBehavior.Loose);
            audit.Setup(port => port.WriteAsync(It.IsAny<SecurityAuditWrite>(), default)).Returns(Task.CompletedTask);
            var clock = new FixedClock();
            var protector = new DataSourceDocumentCursorProtector(new EphemeralDataProtectionProvider());
            var queryProfile = new ODataDataSourceQueryProfile();
            var scopes = new ResourceScopeOperationService(context, context, authorization.Object, null!, null!, scope.Object);
            var references = new ResourceReferenceResolver(store, scope.Object);
            var sources = new DataSourceManagementService(store, references, null!, scopes, null!, null!, context, audit.Object);
            // Acquisitions are seeded at the persistence boundary. This path reads and leases those records without launching Flows.
            var acquisitions = new DataSourceAcquisitionService(store, scopes, context, context, authorization.Object, audit.Object,
                sources, null!, null!, null!, null!, null!, clock);
            var documents = new DataSourceDocumentAccessService(acquisitions, sources, store, context, context, authorization.Object,
                new DescendantResourceUseAuthorizer(scope.Object), null!, protector, clock, Store.Object);
            Queries = new(store, scopes, null!, documents, context, context, authorization.Object, protector, clock, audit.Object, queryProfile);
        }

        public IResourceStore Resources => store;
        public DataSourceQueryService Queries { get; }
        public Mock<IStorePublicationQuery> Store { get; } = new(MockBehavior.Loose);
        public IDisposable Enter() => context.Push(caller);

        public DataSourceAcquisitionResource Retain(string dataset, DateTimeOffset completed)
        {
            var publication = new StoreMaterializationReference(destination.Address, destination.Uid, destination.ModelRevisionUid,
                entitySet, "publication-" + dataset, "publication-digest-" + dataset, profile.ModelDigest, "mapping", null, [new(dataset, "content-" + dataset)]);
            var target = new StorageContentRequest(new(new(owner, ResourceNamespace.Default, "Storage", "datasets"),
                Guid.NewGuid(), 1, "binding"), consumer, new());
            var retained = new StoragePublicationReference(target, publication.PublicationId, "version-" + dataset, 10, "hash-" + dataset)
            { Store = publication };
            var acquisition = new DataSourceAcquisitionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceAcquisition,
                Metadata = new() { Name = "acquisition-" + dataset },
                ScopeRef = owner,
                LogicalScopeRef = owner,
                Uid = Guid.NewGuid(),
                Generation = 1,
                DataSourceUid = source.Uid,
                DataSourceGeneration = source.Generation,
                DataSourceScopeRef = owner,
                DataSourceName = source.Name,
                DataSourceNamespace = source.Namespace,
                WorkspaceId = caller.WorkspaceId,
                TenantId = caller.TenantId,
                CreatedBy = caller.PrincipalId,
                CreatedAt = completed,
                CompletedAt = completed,
                FlowRunId = "run-" + dataset,
                CorrelationId = "correlation-" + dataset,
                RequestHash = "request-" + dataset,
                State = DataSourceAcquisitionState.Succeeded,
                Content = new(retained.Key, retained.Version, retained.Length, retained.Sha256, "object-" + dataset),
                Publication = retained,
                Dataset = new(null!, null!, null!, default, default, "datasets", null!)
                {
                    StructuredIngestion = new(destination, entitySet, new SchemaBindingSnapshot("dataset", "json-schema", null, schema, "source"),
                        Json("{}"), "1", new(owner, source.Namespace, source.Kind, source.Name), null)
                },
                StructuredReceipt = new(publication.PublicationId, publication.PublicationDigest, profile.ModelDigest, 1, "source", "input", "logical",
                    publication.MappingDigest, "application/json", null, [new(dataset, "content-" + dataset)])
            };
            store.Add(acquisition);
            var description = new StorageDocumentDescription(new(true, false, false, true, true, [new(profile.Id, profile.Version, profile.Encoding)]),
                new(), [profile], schema, profile.ModelDigest);
            Store.Setup(port => port.DescribeAsync(publication, consumer, default, null)).ReturnsAsync(description);
            return acquisition;
        }

        public void ReturnPage(DataSourceAcquisitionResource acquisition, string dataset, string? cursor = null, string? next = null) =>
            Store.Setup(port => port.QueryAsync(acquisition.Publication!.Store!, consumer,
                    It.Is<StorageDocumentQuery>(query => query.Cursor == cursor && query.Profile == profile
                        && query.Query.GetProperty("$filter").GetString() == "dataset eq '" + dataset + "'"), default, null))
                .ReturnsAsync(new StorageDocumentPage([new(dataset, "revision", JsonSerializer.SerializeToElement(new { dataset }))], [], next));

        public Task<StoredResource<DataSourceQueryResource>> CreateQueryAsync() => Queries.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceQuery,
            Metadata = new() { Name = "by-dataset" },
            ScopeRef = owner,
            Definition = new()
            {
                DisplayName = "By dataset",
                Selection = new() { Source = new(source.Name, owner, source.Namespace), SourceUid = source.Uid, AcquisitionScope = owner, Contract = new(profile) },
                Query = Json("""{"$filter":"dataset eq 'alpha'"}""")
            }
        }, default);

        public Task<StoredResource<DataSourceQueryResource>> EditQueryAsync(StoredResource<DataSourceQueryResource> draft) =>
            Queries.UpdateAsync(owner, draft.Value.Namespace, draft.Value.Name,
                draft.Value.Definition with { Query = Json("""{"$filter":"dataset eq 'beta'"}""") }, draft.ETag, default);

        public Task<DataSourceQueryVersionResource> PublishAsync(StoredResource<DataSourceQueryResource> draft, string version) =>
            Queries.PublishAsync(owner, draft.Value.Namespace, draft.Value.Name, version, draft.ETag, default);

        public DataSourceQueryReference Reference(DataSourceQueryResource draft) =>
            new() { Query = new(draft.Name, owner, draft.Namespace), QueryUid = draft.Uid };

        public void Retire(DataSourceAcquisitionResource acquisition) =>
            store.Add(acquisition with { ContentRetiredAt = DateTimeOffset.UnixEpoch.AddDays(1) });

        public Task<JsonElement?> InvokeToolAsync(DataSourceQueryResource draft) => new DataSourceQueryMcpTool(Queries, context)
            .ExecuteAsync(new(caller.TenantId, new(caller.WorkspaceId), caller.PrincipalId, "query-call", null,
                JsonSerializer.SerializeToElement(new { query = Reference(draft) }, JsonSerializerOptions.Web),
                ToolDefinitionCallerKind.Agent), default);
    }

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddDays(1);
    }
}
