using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Packs;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeBindingSafetyTests
{
    private static ScopedResourceAddress ReleaseAddress => new(Scope, Namespace, KnowledgeKinds.Knowledge, "articles");

    private static KnowledgeReleaseFixture Releases(Fixture fixture) =>
        new(fixture.Resources, fixture.Definitions, ReleaseAddress, "news-feed", Guid.NewGuid(), "news", Guid.NewGuid(), ["news", "alerts"]);

    [TestMethod]
    public async Task PublicationAndReapplicationCheckTheEntireManifestBeforeVisibility()
    {
        var fixture = new Fixture();
        var service = fixture.Definitions;
        var releases = Releases(fixture);
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => releases.PublishAsync("1.0.0", wrongDigest: "changed"));
        Assert.IsEmpty(await service.ListVersionsAsync(ReleaseAddress, 0, 100, default));
        var release = await releases.PublishAsync("1.0.0");
        var owner = await service.GetAsync(ReleaseAddress, default);
        var writes = fixture.Resources.Writes;
        var replay = (await service.PublishAsync(ReleaseAddress, release.Version, owner.ETag, default)).Value;
        Assert.AreEqual(release.Uid, replay.Uid);
        Assert.AreEqual(release.Digest, replay.Digest);
        var operation = replay.Manifest!.Operations.Single();
        Assert.AreNotEqual(Guid.Empty, replay.Components!.Single().QueryVersionUid);
        Assert.AreEqual(2, operation.Tools.Select(tool => tool.ContractDigest).Distinct().Count());
        Assert.IsTrue(operation.Tools.All(tool => tool.ContractDigest.Length == 64));
        Assert.IsTrue(await service.ValidatePublicationAsync(ReleaseAddress, release.Version, owner.Value.Definition, default));
        var changed = owner.Value.Definition with { Manifest = new([operation with { Members = ["alerts"] }]) };
        Assert.IsFalse(KnowledgeDefinitionService.MatchesDefinition(release, changed));
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            service.ValidatePublicationAsync(ReleaseAddress, release.Version, changed, default));
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            service.ValidatePublicationAsync(ReleaseAddress with { Name = "unbound" }, release.Version, changed, default));
        Assert.AreEqual(writes, fixture.Resources.Writes);
    }

    [TestMethod]
    public async Task BootstrapAndPackPreviewsMatchTheManifestWithoutCreatingOrReplacingARelease()
    {
        var fixture = new Fixture();
        var service = fixture.Definitions;
        var releases = Releases(fixture);
        var release = await releases.PublishAsync("1.0.0");
        var draft = (await service.GetAsync(ReleaseAddress, default)).Value.Definition;
        var bootstrap = new KnowledgeDefinitionBootstrapResourceHandler(service, fixture.Resources);
        var pack = new KnowledgePackResourceHandler(service, fixture.Resources, fixture);
        var context = new BootstrapResourceOperationContext("knowledge", ".", BootstrapProfileScope.Instance);
        var writes = fixture.Resources.Writes;
        var document = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Knowledge,
            Metadata = new() { Name = ReleaseAddress.Name },
            Definition = JsonSerializer.SerializeToElement(new { content = draft, publish = release.Version }, JsonSerializerOptions.Web)
        };
        PackResourceDocument Entry(KnowledgeDefinition definition) => new("knowledge.yaml", document.ApiVersion, document.Kind,
            ReleaseAddress.Name, JsonSerializer.SerializeToElement(new { definition, publication = release.Version }, JsonSerializerOptions.Web));
        var entry = Entry(draft);
        var plan = new PackResourcePlan(Namespace, [entry], [], true);
        Assert.AreEqual(BootstrapResourceDisposition.Skip, (await bootstrap.PlanAsync(document, context, new(), default)).Disposition);
        await pack.ValidateAsync(entry, plan, default);
        var changed = draft with { Manifest = null };
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => pack.ValidateAsync(Entry(changed), plan, default));
        Assert.AreEqual(BootstrapResourceDisposition.Conflict,
            (await bootstrap.PlanAsync(document with
            {
                Definition = JsonSerializer.SerializeToElement(new { content = changed, publish = release.Version }, JsonSerializerOptions.Web)
            }, context, new(), default)).Disposition);
        Assert.AreEqual(writes, fixture.Resources.Writes);

        var owner = await service.GetAsync(ReleaseAddress, default);
        var historical = await service.SetMajorStateAsync(ReleaseAddress, 1, KnowledgeMajorState.Historical, owner.ETag, default);
        var target = new ManagedPackResource
        {
            Kind = document.Kind,
            Name = ReleaseAddress.Name,
            Path = entry.Path,
            Namespace = Namespace,
            VersionToken = historical.ETag
        };
        writes = fixture.Resources.Writes;
        await pack.PublishAsync(entry, target, default);
        Assert.AreEqual(writes, fixture.Resources.Writes);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            pack.PublishAsync(entry, target with { VersionToken = "stale" }, default));
        await service.SetMajorStateAsync(ReleaseAddress, 1, KnowledgeMajorState.Active, historical.ETag, default);
        await releases.PublishAsync("1.1.0", sort: true);
        await releases.PublishAsync("2.0.0", fieldType: "integer");
        var latest = await service.GetAsync(ReleaseAddress, default);
        writes = fixture.Resources.Writes;
        Assert.AreEqual(BootstrapResourceDisposition.Skip, (await bootstrap.PlanAsync(document, context, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await bootstrap.ApplyAsync(document, context, default));
        Assert.AreEqual(latest.ETag, (await service.GetAsync(ReleaseAddress, default)).ETag);
        Assert.AreEqual(release.Digest, (await service.GetVersionAsync(ReleaseAddress, release.Version, default)).Value.Digest);
        Assert.AreEqual(writes, fixture.Resources.Writes);
        await service.UpdateAsync(ReleaseAddress, latest.Value.Definition with { DisplayName = "Local draft" }, latest.ETag, default);
        Assert.AreEqual(BootstrapResourceDisposition.Conflict, (await bootstrap.PlanAsync(document, context, new(), default)).Disposition);
    }

    [TestMethod]
    public async Task FollowingMajorOrdersSemanticVersionsAndIntersectsTheReviewedRightsWithoutMovingAnExactPin()
    {
        var fixture = new Fixture();
        var service = fixture.Definitions;
        var releases = Releases(fixture);
        var first = await releases.PublishAsync("1.0.0");
        var reference = KnowledgeDefinitionService.Reference(first);
        var grant = new KnowledgeReleaseGrant("articles", "titles", [new("title", Sort: true)], ["news"], true, false, ["SearchArticles1"]);
        var follow = new KnowledgeReleasePolicy(1) { Grants = [grant] };
        var pinned = follow with { ExactVersion = "1.0.0" };
        var admitted = await service.ResolveReleaseAsync(reference, follow, Scope, default);
        var minor = await releases.PublishAsync("1.10.0", sort: true, filter: true, addTool: true);
        var patch = await releases.PublishAsync("1.10.1", sort: true, filter: true, addTool: true);
        _ = await releases.PublishAsync("1.2.0", sort: true);
        var major = await releases.PublishAsync("2.0.0", fieldType: "integer");
        Assert.AreNotEqual(first.Digest, minor.Digest);
        Assert.AreNotEqual(minor.Digest, patch.Digest);
        Assert.AreNotEqual(first.Manifest!.Operations.Single().Tools.First().Name, major.Manifest!.Operations.Single().Tools.First().Name);
        var updated = await service.ResolveReleaseAsync(reference, follow, Scope, default);
        Assert.AreEqual("1.10.1", updated.Version);
        Assert.AreEqual(first.Uid, admitted.Uid);
        Assert.AreEqual(first.Uid, (await service.ResolveReleaseAsync(reference, pinned, Scope, default)).Uid);
        var operation = KnowledgeDefinitionService.RequireOperation(updated, follow, "articles", "titles", "SearchArticles1");
        Assert.IsTrue(operation.Fields.Single().Sort);
        Assert.IsFalse(operation.Fields.Single().Filter);
        Assert.IsFalse(operation.Exact);
        Assert.AreEqual("news", operation.Members.Single());
        Assert.AreEqual("SearchArticles1", operation.Tools.Single().Name);
        var previous = KnowledgeDefinitionService.RequireOperation(admitted, pinned, "articles", "titles", "SearchArticles1");
        Assert.IsFalse(previous.Fields.Single().Sort);
        Assert.ThrowsExactly<KnowledgeProjectionException>(() =>
            KnowledgeDefinitionService.RequireOperation(updated, follow, "articles", "titles", "Additional"));
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            service.ResolveReleaseAsync(reference, follow with { Major = 2 }, Scope, default));
        foreach (var invalid in new[] { grant with { Fields = [new("private")] }, grant with { Tools = ["Additional"] },
            grant with { Members = ["other"] }, grant with { Query = "another" } })
            await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
                service.ResolveReleaseAsync(reference, follow with { Grants = [invalid] }, Scope, default));
        var reviewed = follow with { Grants = [grant with { Tools = ["Additional"], Exact = true, Fields = [new("title", Filter: true)] }] };
        var approved = await service.ResolveReleaseAsync(KnowledgeDefinitionService.Reference(patch), reviewed, Scope, default);
        Assert.IsTrue(KnowledgeDefinitionService.RequireOperation(approved, reviewed, "articles", "titles", "Additional").Fields.Single().Filter);
    }

    [TestMethod]
    public async Task BindingOffersContentAndDiscoveryIndependentlyAndPreviewsOnlyTheReviewedOperations()
    {
        var fixture = new Fixture();
        var version = await Releases(fixture).PublishAsync("1.0.0");
        var source = new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Scope,
            Kind = DataSourceResourceKinds.DataSource,
            Uid = version.Components!.Single().SourceUid,
            Generation = 1,
            Metadata = new() { Name = "news", Namespace = Namespace },
            Definition = new() { Enabled = true, DisplayName = "News", Profile = new("news-profile", Scope, Namespace) }
        };
        fixture.Resources.Add(source);
        var query = new StoreOperationRequirement("query");
        var discovery = new StoreOperationRequirement(KnowledgeToolNames.ListSnapshots);
        var unit = new KnowledgeUnitBinding(version.Units.Single().Uid, [query, discovery],
            DataSource: new(new(Scope, Namespace, source.Kind, source.Name), source.Uid, source.Generation),
            PublishedQueryTool: new("SearchArticles1", Scope, Namespace))
        { PublishedDiscoveryTool = new("Discover1", Scope, Namespace) };
        var exact = KnowledgeDefinitionService.Reference(version);
        CreateKnowledgeBindingRequest Request(KnowledgeUnitBinding choice) => new("published", new(exact, Shared, [choice]), Scope, Namespace);
        foreach (var invalid in new[] { unit with { PublishedDiscoveryTool = null }, unit with { Operations = [query] },
            unit with { PublishedDiscoveryTool = unit.PublishedQueryTool } })
            await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
                fixture.Bindings.CreateAsync(Request(invalid), default));

        var bootstrap = new KnowledgeBindingBootstrapResourceHandler(fixture.Definitions, fixture.Bindings, null!,
            fixture.Profiles, fixture.Resources, null!, null!, null!, null!, null!);
        var context = new BootstrapResourceOperationContext("knowledge", ".", BootstrapProfileScope.Instance);
        var document = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeKinds.Binding,
            Metadata = new() { Name = "published" },
            Definition = JsonSerializer.SerializeToElement(new
            {
                knowledge = new { name = ReleaseAddress.Name },
                version = version.Version,
                policy = Shared,
                units = new[] { new { unit = "articles", operations = unit.Operations, dataSource = new { name = source.Name },
                    publishedQueryTool = unit.PublishedQueryTool } }
            }, JsonSerializerOptions.Web)
        };
        var writes = fixture.Resources.Writes;
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => bootstrap.PlanAsync(document, context, new(), default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => bootstrap.ApplyAsync(document, context, default));
        Assert.AreEqual(writes, fixture.Resources.Writes);
        var stored = await fixture.Bindings.CreateAsync(Request(unit), default);
        var address = new ScopedResourceAddress(Scope, Namespace, stored.Value.Kind, stored.Value.Name);
        var tools = new Mock<IKnowledgeUnitOperationTools>(MockBehavior.Strict);
        foreach (var operation in unit.Operations)
        {
            var name = operation == query ? unit.PublishedQueryTool!.Name : unit.PublishedDiscoveryTool!.Name;
            var contract = new KnowledgeUnitToolContract(new(new(Scope, Namespace, "Tool", name), Guid.NewGuid(), 1,
                new(Scope, Namespace, "ToolProvider", "provider"), Guid.NewGuid(), 1, name),
                name, JsonSerializer.SerializeToElement(new { type = "object" }), null, name, null,
                false, null, new(false, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)))
            {
                Snapshot = new(name, "1.0.0", "1.0.0", ["news"], operation == query, operation == query)
                { Discovery = operation == discovery }
            };
            tools.Setup(value => value.DescribeAsync(It.IsAny<KnowledgeBindingResource>(), It.IsAny<KnowledgeUnitBinding>(),
                operation, It.IsAny<CancellationToken>())).ReturnsAsync(contract);
        }
        var offers = new KnowledgeToolOfferService(fixture.Bindings, tools.Object, fixture, fixture.Resources, fixture.Clock);
        var proposal = await offers.PreviewAsync(address, default);
        Assert.HasCount(2, proposal.Operations);
        var reviewed = await offers.PublishAsync(address, new(proposal.Digest, [new(unit.UnitUid, query),
            new(unit.UnitUid, discovery)]), stored.ETag, default);
        foreach (var operation in reviewed.Operations)
        {
            var requirement = new RuntimeKnowledgeRequirement("support", true, new(address, stored.Value.Uid),
                ToolOfferDigest: reviewed.Digest, Operations: [new(unit.UnitUid, operation.Name)]);
            var preview = await fixture.Planning.PreviewAsync(Agent([requirement], []), Scope, [], default);
            Assert.AreEqual("support_articles_" + operation.Operation.Operation, preview.KnowledgeTools.Single().Name);
            var pin = requirement with { Operations = [new(unit.UnitUid, operation.Name) { PinKnowledgeRelease = true }] };
            var planned = await fixture.Planning.PlanAsync([requirement], Scope, [], default);
            var pinned = await fixture.Planning.PlanAsync([pin], Scope, [], default);
            Assert.AreEqual(planned.Single().Binding.Uid, pinned.Single().Binding.Uid);
            Assert.IsFalse(planned.Single().Tools.Single().PinKnowledgeRelease);
            Assert.IsTrue(pinned.Single().Tools.Single().PinKnowledgeRelease);
        }
        var grant = new KnowledgeReleaseGrant("articles", "titles", [], ["news"], false, false, ["Discover1"])
        { Discovery = true };
        var policy = new KnowledgeReleasePolicy(1) { Grants = [grant] };
        var metadata = KnowledgeDefinitionService.RequireOperation(version, policy, "articles", "titles", "Discover1");
        Assert.IsTrue(metadata.Discovery);
        Assert.IsFalse(metadata.Current || metadata.Exact);
        Assert.IsEmpty(metadata.Fields);
        Assert.ThrowsExactly<KnowledgeProjectionException>(() =>
            KnowledgeDefinitionService.RequireOperation(version, policy, "articles", "titles", "SearchArticles1"));
        fixture.Provider.VerifyNoOtherCalls();
    }

    [TestMethod]
    public void PortableOperationPreservesAdoptionAndSelectionRightsButExcludesInstallationEvidence()
    {
        var query = new StoreOperationRequirement("query");
        var contract = new KnowledgeUnitToolContract(new(new(Scope, Namespace, "Tool", "read"), Guid.NewGuid(), 1,
            new(Scope, Namespace, "ToolProvider", "provider"), Guid.NewGuid(), 1, "read"),
            "local", JsonSerializer.SerializeToElement(new { type = "object" }), null, "Titles", null,
            false, null, new(false, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)));
        var baseline = new DataSourceSnapshotTool("read", "1.0.0", "1.0.0", ["news"], false, true)
        { FieldRights = [new("title", Sort: true)] };
        string Fingerprint(DataSourceSnapshotTool policy) =>
            AgentPackInformationBindings.OperationContract(query, contract with { Snapshot = policy });
        foreach (var changed in new[] { baseline with { FollowMajor = false }, baseline with { Current = true },
            baseline with { Members = ["alerts"] }, baseline with { FieldRights = [new("title")] },
            baseline with { Exact = false, Discovery = true } })
            Assert.AreNotEqual(Fingerprint(baseline), Fingerprint(changed));
        var fixedChoice = baseline with { Exact = false, FixedSnapshotId = "local-evidence" };
        Assert.AreNotEqual(Fingerprint(baseline), Fingerprint(fixedChoice));
        Assert.AreEqual(Fingerprint(fixedChoice), Fingerprint(fixedChoice with { FixedSnapshotId = "mapped-evidence" }));
        var selection = new AgentPackInformationBindings.SelectedOperation("articles", "read", Fingerprint(baseline))
        { PinKnowledgeRelease = true };
        var portable = JsonSerializer.Serialize(selection, JsonSerializerOptions.Web);
        Assert.IsTrue(JsonSerializer.Deserialize<AgentPackInformationBindings.SelectedOperation>(portable,
            JsonSerializerOptions.Web)!.PinKnowledgeRelease);
    }

    [TestMethod]
    public async Task PatchCannotAddRightsAndMinorCannotBreakEitherDirectionOfRetainedReads()
    {
        var fixture = new Fixture();
        var releases = Releases(fixture);
        var original = await releases.PublishAsync("1.0.0");
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => releases.PublishAsync("1.0.1", sort: true));
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => releases.PublishAsync("1.1.0", fieldType: "integer"));
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => releases.PublishAsync("1.2.0", current: false));
        var next = await releases.PublishAsync("1.3.0", sort: true);
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => releases.PublishAsync("1.4.0"));
        Assert.AreEqual(original.Units.Single().Uid, next.Units.Single().Uid);
        Assert.HasCount(2, await fixture.Definitions.ListVersionsAsync(ReleaseAddress, 0, 100, default));
    }

    [TestMethod]
    public async Task HistoricalStopsFeedingAndRetirementStopsDeliveryOnlyForTheSelectedMajor()
    {
        var fixture = new Fixture();
        var service = fixture.Definitions;
        var releases = Releases(fixture);
        var first = await releases.PublishAsync("1.0.0");
        var projectionUid = first.Components!.Single().ProjectionUid;
        var projection = new ScopedResourceAddress(Scope, Namespace, ProjectionKinds.Projection, "news-feed");
        fixture.Resources.Add(new ProjectionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Scope,
            Kind = projection.Kind,
            Uid = projectionUid,
            Generation = 1,
            Metadata = new() { Name = projection.Name, Namespace = Namespace },
            Definition = new() { DisplayName = "News" }
        });
        var one = KnowledgeDefinitionService.Reference(first);
        for (var i = 0; i < 1000; i++)
            fixture.Resources.Add(first with
            {
                Metadata = first.Metadata with { Name = $"unrelated-{i}" },
                KnowledgeUid = Guid.NewGuid(),
                Uid = Guid.NewGuid(),
                Manifest = null,
                Components = null
            });
        var two = KnowledgeDefinitionService.Reference(await releases.PublishAsync("2.0.0"));
        Assert.HasCount(2, await service.ListVersionsAsync(ReleaseAddress, 0, 100, default));
        var available = await service.ListProjectionReleasesAsync(projection, projectionUid, 0, 100, default);
        CollectionAssert.AreEqual(new[] { two.Uid, one.Uid }, available.Select(item => item.Uid).ToArray());
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            service.ListProjectionReleasesAsync(projection, Guid.NewGuid(), 0, 100, default));
        var owner = await service.GetAsync(ReleaseAddress, default);
        Assert.AreEqual(one.Uid, (await service.RequireReleaseAsync(one, Scope, true, default)).Uid);
        await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            service.SetMajorStateAsync(ReleaseAddress, 1, KnowledgeMajorState.Historical, "stale", default));
        var state = await service.SetMajorStateAsync(ReleaseAddress, 1, KnowledgeMajorState.Historical, owner.ETag, default);
        Assert.AreEqual(owner.Value.Generation, state.Value.Generation);
        Assert.AreEqual(two.Uid, (await service.ListProjectionReleasesAsync(projection, projectionUid, 0, 100, default)).Single().Uid);
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => service.RequireReleaseAsync(one, Scope, true, default));
        Assert.AreEqual(one.Uid, (await service.RequireReleaseAsync(one, Scope, false, default)).Uid);
        Assert.AreEqual(two.Uid, (await service.RequireReleaseAsync(two, Scope, true, default)).Uid);
        state = await service.SetMajorStateAsync(ReleaseAddress, 1, KnowledgeMajorState.Retired, state.ETag, default);
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => service.ResolveAsync(one, Scope, default));
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() => service.RequireReleaseAsync(one, Scope, true, default));
        await Assert.ThrowsExactlyAsync<KnowledgeProjectionException>(() =>
            service.SetMajorStateAsync(ReleaseAddress, 1, KnowledgeMajorState.Active, state.ETag, default));
        Assert.AreEqual(one.Digest, (await service.GetVersionAsync(ReleaseAddress, "1.0.0", default)).Value.Digest);
        Assert.AreEqual(two.Uid, (await service.RequireReleaseAsync(two, Scope, true, default)).Uid);
    }
}
