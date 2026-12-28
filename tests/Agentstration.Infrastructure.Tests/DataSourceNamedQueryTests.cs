using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.DataSources;
using Agentstration.Infrastructure.Knowledge;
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
    public async Task LatestQueryAndAcquisitionReadPastTheStorePageAndExactPinsSurviveInventoryOverflow()
    {
        var fixture = new Fixture(contentOptions: new() { DocumentQueryMaximumInventory = 1001 });
        using var caller = fixture.Enter();
        var alpha = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        var draft = await fixture.CreateQueryAsync();
        var first = await fixture.PublishAsync(draft, "A");
        var reference = fixture.Reference(draft.Value);
        // Keep the older matches on page one and put the latest publication and acquisition on page two.
        for (var i = 1; i < 1000; i++)
        {
            fixture.Add(first with { Metadata = new() { Name = $"other-query-{i}" }, Uid = Guid.NewGuid(), QueryUid = Guid.NewGuid() });
            fixture.Add(alpha with { Metadata = new() { Name = $"other-input-{i}" }, Uid = Guid.NewGuid(), DataSourceUid = Guid.NewGuid() });
        }
        var latest = await fixture.PublishAsync(await fixture.EditQueryAsync(draft), "B");
        var beta = fixture.Retain("beta", DateTimeOffset.UnixEpoch.AddSeconds(1));
        fixture.ReturnPage(alpha, "alpha");
        fixture.ReturnPage(beta, "beta");

        var fresh = await fixture.Queries.ExecuteAsync(reference, new(), null, null, default);
        Assert.AreEqual(latest.Uid, fresh.QueryVersionUid);
        Assert.AreEqual(beta.Uid, fresh.Result.AcquisitionUid);

        fixture.Retain("gamma", DateTimeOffset.UnixEpoch.AddSeconds(2));
        var overflow = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            fixture.Queries.ExecuteAsync(reference, new(), null, null, default));
        Assert.AreEqual("data_source_document_inventory_limit", overflow.Code);

        var exact = await fixture.Queries.ExecuteAsync(reference with { Version = first.Version }, new(), null,
            new(alpha.Name, alpha.Uid), default);
        Assert.AreEqual(first.Uid, exact.QueryVersionUid);
        Assert.AreEqual(alpha.Uid, exact.Result.AcquisitionUid);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task KnowledgeCollectionPreparationReadsPastTheStorePageAndEnforcesItsInventoryLimit()
    {
        const int limit = 1001;
        var fixture = new Fixture();
        var alpha = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        // Page one contains an older match and entries from other Data Sources.
        for (var i = 1; i < 1000; i++)
            fixture.Add(alpha with { Metadata = new() { Name = $"unrelated-{i}" }, Uid = Guid.NewGuid(), DataSourceUid = Guid.NewGuid() });
        var beta = fixture.Retain("beta", DateTimeOffset.UnixEpoch.AddSeconds(1));

        var prepared = await fixture.PrepareCollectionAsync(limit);
        Assert.AreEqual(beta.Uid, prepared.Uid);

        fixture.Retain("gamma", DateTimeOffset.UnixEpoch.AddSeconds(2));
        var overflow = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() => fixture.PrepareCollectionAsync(limit));
        Assert.AreEqual("knowledge_acquisition_inventory_limit", overflow.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false)]
    [DataRow(true)]
    public async Task QueryRelaysCheckTheLatestContractAcrossPagesAndPreserveExactPins(bool changeContract)
    {
        var fixture = new Fixture();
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
        var fixture = new Fixture();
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

    [TestMethod]
    [TestCategory("Component")]
    public async Task RetainedTraversalKeepsItsAcquisitionAndRejectsSnapshotQueriesAndSelectors()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var input = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        fixture.ReturnPage(input, "alpha");
        var draft = await fixture.CreateQueryAsync();
        var original = await fixture.PublishAsync(draft, "1.0.0");
        var reference = fixture.Reference(draft.Value);
        Task<RetainedQueryTraversal> Admit(DataSourceQueryExecutionRequest request, string contract) =>
            fixture.Queries.AdmitTraversalAsync(reference, request, contract, false, new(input.Name, input.Uid), Guid.NewGuid(),
                (_, _, _, _, _) => throw new InvalidOperationException("The acquisition is already pinned."), default);

        var retained = await Admit(new(), original.ContractDigest);
        foreach (var request in new DataSourceQueryExecutionRequest[]
        {
            new() { SnapshotId = "S1" }, new() { Contribution = "news" },
            new() { ArtifactId = "article" }, new() { KnowledgeVersion = "1.0.0" }
        })
            await AssertInvalidAsync(() => Admit(request, original.ContractDigest));

        var updated = await fixture.Queries.UpdateAsync(original.ScopeRef!.Value, original.Namespace, original.QueryName,
            original.Definition with
            {
                Snapshot = new("news", "articles", 1, ["news"], true, true)
                { KnowledgeUid = Guid.NewGuid(), ProjectionUid = Guid.NewGuid(), Projection = "daily" },
                Fields = [new("dataset", Filter: true)],
                Query = Json("{}")
            }, draft.ETag, default);
        var snapshot = await fixture.PublishAsync(updated, "2.0.0");
        fixture.Store.Invocations.Clear();
        await AssertInvalidAsync(() => Admit(new(), snapshot.ContractDigest));
        var incompatible = new RetainedQueryTraversal(reference with { Version = snapshot.Version }, snapshot.Uid,
            snapshot.DefinitionDigest, snapshot.ContractDigest, retained.Documents);
        await AssertInvalidAsync(() => fixture.Queries.ReadTraversalAsync(incompatible, new(0), default));
        fixture.Store.VerifyNoOtherCalls();
        fixture.Gateway.VerifyNoOtherCalls();

        var (page, _) = await fixture.Queries.ReadTraversalAsync(retained, new(0), default);
        Assert.AreEqual(original.Uid, page.QueryVersionUid);
        Assert.AreEqual(input.Uid, page.Result.AcquisitionUid);
        Assert.AreEqual("alpha", page.Result.Page.Documents.Single().Id);

        static async Task AssertInvalidAsync(Func<Task> action)
        {
            var error = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(action);
            Assert.AreEqual("data_source_traversal_invalid", error.Code);
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    [DataRow(false, true, true)]
    [DataRow(true, true, true)]
    [DataRow(false, true, false)]
    [DataRow(false, false, true)]
    [DataRow(true, true, false)]
    [DataRow(true, false, true)]
    public async Task SnapshotPagesRetainThePublicationAcrossRefreshAndDenySubstitutions(
        bool throughTool, bool allowCurrent, bool allowExact)
    {
        var fixture = new Fixture();
        using var context = fixture.Enter();
        var input = fixture.Retain("N1", DateTimeOffset.UnixEpoch);
        var original = fixture.Seal(input, "S1", "A", "B");
        var sealedEmpty = fixture.Seal(fixture.Retain("archive", input.CompletedAt!.Value), "S1");
        var empty = sealedEmpty with
        {
            Evidence = sealedEmpty.Evidence with { Contribution = "archive", ArtifactId = "artifact-archive" }
        };
        var successor = fixture.Seal(fixture.Retain("N2", DateTimeOffset.UnixEpoch.AddMinutes(1)), "S2", "C");
        var current = original;
        // The Tool can be narrower than its combined Query. Direct calls use the published policy itself.
        var policy = new DataSourceSnapshotPolicy("news", "articles", 1, ["news", "archive"],
            throughTool || allowCurrent, throughTool || allowExact)
        { KnowledgeUid = Guid.NewGuid(), ProjectionUid = Guid.NewGuid(), Projection = "daily" };
        var draft = await fixture.CreateQueryAsync(policy);
        var version = await fixture.PublishAsync(draft, "1.0.0");
        var reference = fixture.Reference(draft.Value) with { Version = throughTool ? version.Version : null };
        var admission = new SnapshotAdmission("1.0.0", "release", version.Version, version.DefinitionDigest,
            version.ContractDigest, version.Definition.Fields!, policy.Members, allowCurrent, allowExact, false, "authorized");
        var live = admission;
        DataSourceSnapshotTool? offer = throughTool
            ? new("search", "1.0.0", "1.0.0", policy.Members, allowCurrent, allowExact) : null;
        SnapshotCaller? caller = throughTool ? new("publication", "run", "invocation") : null;
        fixture.Gateway.Setup(service => service.AuthorizeAsync(It.IsAny<DataSourceQueryVersionResource>(),
            It.IsAny<string?>(), offer, caller, original.Consumer.ConsumerScopeRef, default)).ReturnsAsync(() => live);
        fixture.Gateway.Setup(service => service.ResolveAsync(It.IsAny<DataSourceQueryVersionResource>(), admission,
            caller, null, "news", null, original.Consumer.ConsumerScopeRef, default)).ReturnsAsync(() => current);
        fixture.Gateway.Setup(service => service.ResolveAsync(It.IsAny<DataSourceQueryVersionResource>(), admission,
            caller, "S1", "news", null, original.Consumer.ConsumerScopeRef, default)).ReturnsAsync(original);
        fixture.Gateway.Setup(service => service.ResolveAsync(It.IsAny<DataSourceQueryVersionResource>(), admission,
            caller, "S1", "archive", null, original.Consumer.ConsumerScopeRef, default)).ReturnsAsync(empty);
        foreach (var target in new[] { original, empty, successor })
            fixture.Gateway.Setup(service => service.ResolveAsync(It.IsAny<DataSourceQueryVersionResource>(), admission,
                caller, target.Evidence.SnapshotId, target.Evidence.Contribution, target.Evidence.ArtifactId, original.Consumer.ConsumerScopeRef, default))
                .ReturnsAsync(target);

        Task<DataSourceQueryExecutionResult> Run(DataSourceQueryExecutionRequest request, SnapshotCaller? other = null) =>
            fixture.Queries.ExecuteAsync(reference, request, throughTool ? version.ContractDigest : null, null,
                false, null, default, offer, other ?? caller, throughTool);
        var omitted = new DataSourceQueryExecutionRequest { Contribution = "news", PageSize = 1 };
        var exact = omitted with { SnapshotId = "S1" };
        if (!allowCurrent || !allowExact)
        {
            var denied = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(allowCurrent ? exact : omitted));
            Assert.AreEqual("data_source_query_snapshot_selection", denied.Code);
            fixture.Store.Verify(port => port.QueryAsync(It.IsAny<StoreMaterializationReference>(), It.IsAny<StorageResolutionContext>(),
                It.IsAny<StorageDocumentQuery>(), default, It.IsAny<Guid?>()), Times.Never());
        }
        var first = await Run(allowExact ? exact : omitted);
        Assert.AreEqual("A", first.Result.Page.Documents.Single().Id);
        Assert.AreEqual(original.Evidence, first.Snapshot);
        Assert.IsNotNull(first.NextCursor);
        if (!allowCurrent || !allowExact) return;
        var next = new DataSourceQueryExecutionRequest { Cursor = first.NextCursor };
        current = successor;
        await fixture.PublishAsync(draft, "1.1.0");
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(next with { SnapshotId = "S2" }));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(next with { Contribution = "alerts" }));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(next with { ArtifactId = "other" }));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(next with { Cursor = "invalid" }));
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(next with { AcquisitionId = input.Name }));
        if (caller is not null)
            await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(next, caller with { Invocation = "other" }));
        live = admission with { Authority = "revoked" };
        await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(next));
        live = admission;
        var second = await Run(next);
        Assert.AreEqual(first.QueryVersionUid, second.QueryVersionUid);
        Assert.AreEqual(first.Snapshot, second.Snapshot);
        Assert.AreEqual("B", second.Result.Page.Documents.Single().Id);
        Assert.AreEqual(1, second.Result.Records!.Single().MemberOrdinal);
        Assert.IsNull(second.NextCursor);
        var fresh = await Run(new() { Contribution = "news" });
        Assert.AreEqual("C", fresh.Result.Page.Documents.Single().Id);
        Assert.AreEqual("S2", fresh.Snapshot!.SnapshotId);
        var replay = await Run(exact);
        Assert.AreEqual(first.Snapshot, replay.Snapshot);
        Assert.AreEqual("A", replay.Result.Page.Documents.Single().Id);

        var archive = await Run(exact with { Contribution = "archive" });
        Assert.AreEqual(empty.Evidence, archive.Snapshot);
        Assert.IsEmpty(archive.Result.Page.Documents);
        Assert.IsEmpty(archive.Result.Records!);
        Assert.IsNull(archive.NextCursor);
        fixture.Store.Verify(port => port.QueryAsync(empty.Publication, empty.Consumer, It.IsAny<StorageDocumentQuery>(),
            default, empty.Evidence.ReadModelRevisionUid), Times.Once());

        fixture.Clock.Now = fixture.Clock.Now.AddDays(1);
        var expired = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() => Run(next));
        Assert.AreEqual("data_source_document_cursor_invalid", expired.Code);
        fixture.Store.Verify(port => port.QueryAsync(It.IsAny<StoreMaterializationReference>(), It.IsAny<StorageResolutionContext>(),
            It.IsAny<StorageDocumentQuery>(), default, It.IsAny<Guid?>()), Times.Exactly(5));
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task NamedCursorRejectsAnotherScopeAndRechecksLiveExecutionPermission()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var alpha = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        fixture.ReturnPage(alpha, "alpha", next: "provider-next");
        var draft = await fixture.CreateQueryAsync();
        await fixture.PublishAsync(draft, "A");
        var reference = fixture.Reference(draft.Value);
        var first = await fixture.Queries.ExecuteAsync(reference, new(), null, null, default);
        Assert.IsNotNull(first.NextCursor);
        var continuation = new DataSourceQueryExecutionRequest { Cursor = first.NextCursor };
        var other = reference with { Query = reference.Query with { ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) } };
        var error = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            fixture.Queries.ExecuteAsync(other, continuation, null, null, default));
        Assert.AreEqual("data_source_query_cursor_invalid", error.Code);
        var changed = continuation with { Filters = [new("dataset", "eq", Json("\"changed\""))] };
        error = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            fixture.Queries.ExecuteAsync(reference, changed, null, null, default));
        Assert.AreEqual("data_source_query_cursor_invalid", error.Code);
        fixture.RevokeExecution();
        await Assert.ThrowsAsync<AuthorizationDeniedException>(() =>
            fixture.Queries.ExecuteAsync(reference, continuation, null, null, default));
        fixture.Store.Verify(port => port.QueryAsync(It.IsAny<StoreMaterializationReference>(),
            It.IsAny<StorageResolutionContext>(), It.IsAny<StorageDocumentQuery>(), default, null), Times.Once());
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task PublishedSnapshotQueryFiltersTheBusinessDayIndependentlyOfAcquisitionAndPublication()
    {
        var fixture = new Fixture(recordSchema: Json("""
            {"type":"object","properties":{"dataset":{"type":"string"},"businessDate":{"type":"string"}},
             "required":["dataset","businessDate"]}
            """));
        using var context = fixture.Enter();
        // Same publication window as the Knowledge discovery test. Only the record carries businessDate.
        var published = new DateTimeOffset(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
        fixture.Clock.Now = published.AddDays(1);
        var input = fixture.Retain("prices", published.AddDays(-1));
        var target = fixture.Seal(input, "a", "0000000000");
        var draft = await fixture.CreateQueryAsync(new("news", "articles", 1, ["news"], true, true)
        { KnowledgeUid = Guid.NewGuid(), ProjectionUid = Guid.NewGuid(), Projection = "daily" },
            [new("dataset"), new("businessDate", Return: false, Filter: true)]);
        var version = await fixture.PublishAsync(draft, "1.0.0");
        var reference = fixture.Reference(draft.Value) with { Version = version.Version };
        var admission = new SnapshotAdmission("1.0.0", "release", version.Version, version.DefinitionDigest,
            version.ContractDigest, version.Definition.Fields!, ["news"], true, true, false, "authorized");
        fixture.Gateway.Setup(service => service.AuthorizeAsync(It.IsAny<DataSourceQueryVersionResource>(),
            It.IsAny<string?>(), null, null, target.Consumer.ConsumerScopeRef, default)).ReturnsAsync(admission);
        fixture.Gateway.Setup(service => service.ResolveAsync(It.IsAny<DataSourceQueryVersionResource>(), admission,
            null, "a", "news", It.IsAny<string?>(), target.Consumer.ConsumerScopeRef, default)).ReturnsAsync(target);

        var profile = new ODataDataSourceQueryProfile();
        var revision = target.Evidence.ReadModelRevisionUid;
        var model = await fixture.Store.Object.DescribeAsync(target.Publication, target.Consumer, default, revision);
        var records = Json("""[{"dataset":"prices","businessDate":"2026-11-15"}]""");
        fixture.Store.Setup(port => port.QueryAsync(target.Publication, target.Consumer, It.IsAny<StorageDocumentQuery>(), default, revision))
            .ReturnsAsync((StoreMaterializationReference _, StorageResolutionContext _, StorageDocumentQuery request, CancellationToken _, Guid? _) =>
                profile.Evaluate(model, request.Query, records, 0, request.PageSize));

        Task<DataSourceQueryExecutionResult> Read(DateOnly day) => fixture.Queries.ExecuteAsync(reference, new()
        {
            SnapshotId = "a",
            Contribution = "news",
            Filters = [new("businessDate", "eq", JsonSerializer.SerializeToElement(day))]
        }, null, null, default);
        var result = await Read(new(2026, 11, 15));
        Assert.AreEqual(target.Evidence, result.Snapshot);
        var row = result.Result.Page.Documents.Single().Value;
        Assert.AreEqual("prices", row.GetProperty("dataset").GetString());
        Assert.IsFalse(row.TryGetProperty("businessDate", out _));
        foreach (var date in new[] { input.CompletedAt!.Value, published })
        {
            var empty = await Read(DateOnly.FromDateTime(date.UtcDateTime));
            Assert.AreEqual(result.Snapshot, empty.Snapshot);
            Assert.IsEmpty(empty.Result.Page.Documents);
        }
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task UnpinnedQueryRejectsAnIncompatibleLatestContractBeforeReadingAnyRows()
    {
        var fixture = new Fixture();
        using var caller = fixture.Enter();
        var alpha = fixture.Retain("alpha", DateTimeOffset.UnixEpoch);
        var draft = await fixture.CreateQueryAsync();
        var first = await fixture.PublishAsync(draft, "A");
        var reference = fixture.Reference(draft.Value);
        var projected = await fixture.Queries.UpdateAsync(draft.Value.ScopeRef!.Value, draft.Value.Namespace, draft.Value.Name,
            draft.Value.Definition with { Query = Json("""{"$select":"dataset"}""") }, draft.ETag, default);
        var newer = await fixture.PublishAsync(projected, "B");
        Assert.AreNotEqual(first.ContractDigest, newer.ContractDigest);
        var mismatch = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
            fixture.Queries.ExecuteAsync(reference, new(), first.ContractDigest, null, default));
        Assert.AreEqual("data_source_query_contract_mismatch", mismatch.Code);
        fixture.Store.Verify(port => port.QueryAsync(It.IsAny<StoreMaterializationReference>(),
            It.IsAny<StorageResolutionContext>(), It.IsAny<StorageDocumentQuery>(), default, null), Times.Never());

        fixture.ReturnPage(alpha, "alpha");
        var pinned = await fixture.Queries.ExecuteAsync(reference with { Version = "A" }, new(), first.ContractDigest, null, default);
        Assert.AreEqual(first.Uid, pinned.QueryVersionUid);
        Assert.AreEqual(alpha.Uid, pinned.Result.AcquisitionUid);
        // Only the managed relay explicitly opts into compatible-version resolution.
        var managed = await fixture.Queries.ExecuteAsync(reference, new(), first.ContractDigest, null, true, default);
        Assert.AreEqual(first.Uid, managed.QueryVersionUid);
    }

    private sealed class Fixture
    {
        private readonly Mock<IAuthorizationService> authorization = new(MockBehavior.Loose);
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

        public Fixture(DataSourceAcquisitionPolicy? policy = null, DataSourceContentOptions? contentOptions = null,
            JsonElement? recordSchema = null)
        {
            if (recordSchema is { } model) schema = model;
            owner = ResourceScopeRef.Workspace(caller.WorkspaceId);
            store = new(context, maximumPageSize: 1000);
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
            foreach (var permission in new[] { AuthorizationPermissions.ResourcesWrite, AuthorizationPermissions.ResourcesRead,
                AuthorizationPermissions.RunsRead, AuthorizationPermissions.RunsExecute })
                authorization.Setup(port => port.EnsurePermissionAsync(caller, permission, default)).Returns(Task.CompletedTask);
            var audit = new Mock<ISecurityAuditWriter>(MockBehavior.Loose);
            audit.Setup(port => port.WriteAsync(It.IsAny<SecurityAuditWrite>(), default)).Returns(Task.CompletedTask);
            var clock = Clock;
            var protector = new DataSourceDocumentCursorProtector(new EphemeralDataProtectionProvider());
            var queryProfile = new ODataDataSourceQueryProfile();
            var scopes = new ResourceScopeOperationService(context, context, authorization.Object, null!, null!, scope.Object);
            var references = new ResourceReferenceResolver(store, scope.Object);
            var sources = new DataSourceManagementService(store, references, null!, scopes, null!, null!, context, audit.Object);
            // Acquisitions are seeded at the persistence boundary. This path reads and leases those records without launching Flows.
            var acquisitions = new DataSourceAcquisitionService(store, scopes, context, context, authorization.Object, audit.Object,
                sources, null!, null!, null!, null!, null!, clock);
            var documents = new DataSourceDocumentAccessService(acquisitions, sources, store, context, context, authorization.Object,
                new DescendantResourceUseAuthorizer(scope.Object), null!, protector, clock, Store.Object, contentOptions: contentOptions);
            Queries = new(store, scopes, null!, documents, context, context, authorization.Object, protector, clock, audit.Object, queryProfile, snapshots: Gateway.Object);
        }

        public IResourceStore Resources => store;
        public DataSourceQueryService Queries { get; }
        public FixedClock Clock { get; } = new();
        public Mock<IDataSourceSnapshotGateway> Gateway { get; } = new(MockBehavior.Strict);
        public SnapshotTarget Seal(DataSourceAcquisitionResource input, string snapshot, params string[] labels)
        {
            var revision = destination.ModelRevisionUid;
            var publication = input.Publication!.Store! with
            { Members = labels.Select(label => new StoreMaterializedRecord(label, "digest-" + label)).ToArray() };
            var description = new StorageDocumentDescription(new(true, false, false, true, true, [new(profile.Id, profile.Version, profile.Encoding)]),
                new(), [profile], schema, profile.ModelDigest);
            Store.Setup(port => port.DescribeAsync(publication, consumer, default, revision)).ReturnsAsync(description);
            if (labels.Length == 0)
                Store.Setup(port => port.QueryAsync(publication, consumer,
                        It.Is<StorageDocumentQuery>(query => query.Cursor == null && query.Profile == profile), default, revision))
                    .ReturnsAsync(new StorageDocumentPage([], []));
            for (var index = 0; index < labels.Length; index++)
            {
                var label = labels[index];
                var before = index == 0 ? null : "provider-" + index;
                var after = index + 1 == labels.Length ? null : "provider-" + (index + 1);
                Store.Setup(port => port.QueryAsync(publication, consumer,
                        It.Is<StorageDocumentQuery>(query => query.Cursor == before && query.Profile == profile), default, revision))
                    .ReturnsAsync(new StorageDocumentPage([new(label, "revision", JsonSerializer.SerializeToElement(new { dataset = label }))], [], after));
            }
            return new(publication, consumer, new("news", "1.0.0", "release", "daily", snapshot, "1.0.0", "news",
                "artifact-" + snapshot, publication.PublicationDigest, revision, null, null));
        }
        public Mock<IStorePublicationQuery> Store { get; } = new(MockBehavior.Loose);
        public void RevokeExecution() =>
            authorization.Setup(port => port.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, default))
                .ThrowsAsync(new AuthorizationDeniedException(AuthorizationPermissions.RunsExecute));
        public IDisposable Enter() => context.Push(caller);
        public void Add(Resource value) => store.Add(value);

        public async Task<DataSourceAcquisitionResource> PrepareCollectionAsync(int limit)
        {
            var origin = ExecutionOriginEvidence.User(caller.PrincipalId, "collection-test", LogicalContextKind.FlowRun);
            using var scope = context.Push(caller with { VerifiedOrigin = origin });
            var options = new DataSourceContentOptions { DocumentQueryMaximumInventory = limit };
            var preparation = new KnowledgeToolAcquisition(null!, null!, store, context, context, authorization.Object, [],
                options, Clock, null!);
            var retainedSource = source with
            {
                Definition = source.Definition with
                {
                    Dataset = new(new(new(owner, ResourceNamespace.Default, "Storage", "datasets"), Guid.NewGuid(), 1, "binding"), new(), null!)
                }
            };
            return await preparation.PrepareLatestAsync(retainedSource, owner, caller.TenantId, caller.WorkspaceId,
                "collection-test", null, default);
        }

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

        public Task<StoredResource<DataSourceQueryResource>> CreateQueryAsync(DataSourceSnapshotPolicy? snapshot = null,
            IReadOnlyList<DataSourceQueryField>? fields = null) => Queries.CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceQuery,
                Metadata = new() { Name = "by-dataset" },
                ScopeRef = owner,
                Definition = new()
                {
                    DisplayName = "By dataset",
                    Selection = new() { Source = new(source.Name, owner, source.Namespace), SourceUid = source.Uid, AcquisitionScope = owner, Contract = new(profile) },
                    Snapshot = snapshot,
                    Fields = snapshot is null ? null : fields ?? [new("dataset", Filter: true)],
                    Query = snapshot is null ? Json("""{"$filter":"dataset eq 'alpha'"}""") : Json("{}")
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
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch.AddDays(1);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
