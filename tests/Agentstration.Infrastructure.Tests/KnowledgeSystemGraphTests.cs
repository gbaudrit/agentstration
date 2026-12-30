using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Storage.Contracts;
using Agentstration.SystemGraph.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task SupersededSnapshotKeepsItsOwnGraphPinsAfterProjectionAndStorageChange()
    {
        var fixture = new Fixture();
        using var requestScope = fixture.Push();
        var scope = fixture.Source.ScopeRef!.Value;
        var artifact = fixture.Snapshot.Artifacts.Single();
        var output = artifact.Content!;
        var inputStorage = new StorageRevisionReference(new(scope, fixture.Source.Namespace, StorageResourceKinds.Storage, "input"),
            Guid.NewGuid(), 3, "input-binding");
        var retained = new KnowledgeStorageInput(inputStorage, "private-input-key", "input-version", 10, "input-digest");
        var input = Input("feed", "raw-a", scope) with { StorageInput = retained };
        var first = fixture.Snapshot with { PublishedAt = new HistoryClock().Now, ProjectionInputs = [input] };
        fixture.Store.Add(first);

        var profileUid = Guid.NewGuid();
        var newOutput = output.Target.Storage with { Generation = 2, BindingDigest = "new-binding" };
        var newInput = Input("feed", "raw-b", scope) with
        {
            DataSourceUid = input.DataSourceUid,
            DataSourceGeneration = 2,
            AcquisitionId = "acquisition-b"
        };
        var current = fixture.Source with
        {
            Generation = 2,
            Definition = fixture.Source.Definition with { Output = new(newOutput, new()) },
            Composition = new()
            {
                ProjectionFlow = first.ProjectionFlow,
                DependencyHash = "new-dependencies",
                DataSources = [Dependency(newInput) with { ProfileUid = profileUid, ProfileVersion = "2.0.0" }]
            }
        };
        var second = first with
        {
            Metadata = new() { Name = "snapshot-b" },
            Uid = Guid.NewGuid(),
            PublishedAt = first.PublishedAt.AddMinutes(1),
            RequestHash = "request-b",
            KnowledgeSourceGeneration = current.Generation,
            ProjectionUid = Guid.NewGuid(),
            ProjectionId = "projection-b",
            ProjectionFlowRunId = "run-b",
            ProjectionInputs = [newInput],
            Artifacts = [artifact with
            {
                ArtifactId = "document-b",
                Content = output with { Target = output.Target with { Storage = newOutput }, Key = "private-output-b", Version = "output-b" }
            }]
        };
        fixture.Store.Add(current);
        fixture.Store.Add(second);
        fixture.Store.Add(fixture.Observed with { ActiveSnapshotUid = second.Uid, ActiveSnapshotName = second.Name });

        // The catalog knows only present-day generations. Historical pins must come from the Snapshot.
        var identities = new Mock<IResourceIdentityCatalog>(MockBehavior.Strict);
        Register(input.DataSourceUid, DataSourceResourceKinds.DataSource, input.DataSourceName, newInput.DataSourceGeneration);
        Register(profileUid, DataSourceResourceKinds.DataSourceProfile, "profile", 2);
        Register(inputStorage.StorageUid, inputStorage.Storage.Kind, inputStorage.Storage.Name, 4);
        Register(newOutput.StorageUid, newOutput.Storage.Kind, newOutput.Storage.Name, newOutput.Generation);
        var contributor = new KnowledgeSystemGraphContributor(fixture.Store, identities.Object);
        var graph = await contributor.ReadAsync(scope, default).ToArrayAsync();

        Assert.AreEqual(second.Uid, (await fixture.Snapshots.GetActiveAsync(fixture.Id, default))!.Snapshot.Uid);
        var history = await fixture.Snapshots.GetAsync(new(first.Name), default);
        Assert.AreEqual(KnowledgeSnapshotLifecycleState.Superseded, history.LifecycleState);
        Assert.AreEqual(input.AcquisitionUid, history.Snapshot.ProjectionInputs.Single().AcquisitionUid);
        var projection = graph.Single(item => item.BindingOwnerNodeId == SystemGraphIds.Definition(current.Uid));
        Assert.AreEqual(SystemGraphIds.Publication(profileUid, "2.0.0"),
            projection.Relations.Single(edge => edge.SourceField == "composition.dataSources[feed].profile").Target);
        var latest = graph.Single(item => item.BindingOwnerNodeId == SystemGraphIds.Publication(current.Uid, second.Name));
        Assert.AreEqual("output-b", latest.Relations.Single(edge => edge.SourceField == "artifacts.storage").SelectedPublication);

        var id = SystemGraphIds.Publication(current.Uid, first.Name);
        var historical = graph.Single(item => item.BindingOwnerNodeId == id);
        var node = historical.Nodes.Single(item => item.Id == id);
        Assert.AreEqual(current.Uid, node.Identity.ResourceUid);
        Assert.AreEqual(scope, node.Identity.OwnerScope);
        Assert.AreEqual(first.Name, node.Evidence!.Publication);
        Assert.AreEqual(first.Uid, node.Evidence.PublicationUid);
        Assert.AreEqual(first.KnowledgeSourceGeneration, node.Evidence.Generation);
        Assert.AreEqual(first.RequestHash, node.Evidence.Hash);
        Assert.AreEqual(first.PublishedAt, node.Evidence.PublishedAt);
        Assert.AreEqual(new SystemGraphRelation(id, SystemGraphIds.Generation(input.DataSourceUid, input.DataSourceGeneration),
            "exact-dependency", "projectionInputs[feed].source", "recorded-pin"),
            historical.Relations.Single(edge => edge.SourceField == "projectionInputs[feed].source"));
        AssertPin("projectionInputs[feed].storage", inputStorage, retained.Version, retained.Sha256);
        AssertPin("artifacts.storage", output.Target.Storage, output.Version, output.Sha256);
        Assert.IsFalse(historical.Relations.Any(edge => edge.Target == SystemGraphIds.Publication(profileUid, "2.0.0")));
        var serialized = JsonSerializer.Serialize(graph);
        Assert.DoesNotContain(retained.Key, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(output.Key, serialized, StringComparison.Ordinal);
        Assert.DoesNotContain("private-output-b", serialized, StringComparison.Ordinal);
        Assert.DoesNotContain(input.AcquisitionId, serialized, StringComparison.Ordinal);
        Assert.IsEmpty(fixture.Publications.Reads);
        Assert.AreEqual(0, fixture.Resolver.Calls);
        Assert.AreEqual(0, fixture.Store.Writes);

        void Register(Guid uid, string kind, string name, long generation) =>
            identities.Setup(catalog => catalog.GetIdentityByUidAsync(uid, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceIdentitySnapshot(uid, scope, current.Namespace, kind, name, generation, null, "etag"));

        void AssertPin(string field, StorageRevisionReference storage, string? version, string? digest) =>
            Assert.AreEqual(new SystemGraphRelation(id, SystemGraphIds.Generation(storage.StorageUid, storage.Generation),
                "exact-dependency", field, "recorded-pin")
            {
                SelectedPublication = version,
                ExpectedHash = digest,
                BindingHash = storage.BindingDigest
            }, historical.Relations.Single(edge => edge.SourceField == field));
    }
}
