using System.Runtime.CompilerServices;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapSchemaMigrationImpactDeltaTests
{
    [TestMethod]
    public async Task ExactRebindPreservesAQueryPublicationStillPinnedToTheOldSchema()
    {
        var fixture = new Fixture();
        var before = await fixture.CaptureAsync();
        Assert.AreEqual(2, before.Comparison.Previous.Paths.Count(path => path.Nodes[^1] == fixture.QueryRoot));
        var approval = fixture.Approve(before);

        fixture.Rebind();
        var after = await fixture.CaptureAsync();
        Assert.AreEqual(1, after.Comparison.Previous.Paths.Count(path => path.Nodes[^1] == fixture.QueryRoot));
        Assert.IsTrue(fixture.Matches(approval, after));
    }

    [TestMethod]
    [DataRow("retained-pin")]
    [DataRow("consumer-neighborhood")]
    [DataRow("wrong-receipt")]
    [DataRow("truncated")]
    [DataRow("cycle")]
    [DataRow("unexpected-successor-use")]
    public async Task RebindRefusesOtherDriftOrAnIncompleteObservation(string drift)
    {
        var fixture = new Fixture();
        var approval = fixture.Approve(await fixture.CaptureAsync());

        fixture.Rebind(drift);
        var after = await fixture.CaptureAsync(maximumPaths: drift == "truncated" ? 1 : 200);

        Assert.IsFalse(fixture.Matches(approval, after, wrongReceipt: drift == "wrong-receipt"));
    }

    [TestMethod]
    public async Task PreviewRefusesANeighborhoodFactThatWouldLoseItsOnlyObservation()
    {
        var fixture = new Fixture("unattested-old-neighborhood");

        Assert.IsNull(fixture.TryApprove(await fixture.CaptureAsync()));
    }

    private sealed class Fixture
    {
        private const string SchemaHash = "sha256:267304344da5a2a3a11126a6e677a91eeac43afa2cedd91b524176d339639aa56";
        private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("f34fe694-9863-4f75-bfda-1219235299c3"));
        private static readonly ResourceNamespace Namespace = new("catalogue");
        private readonly SystemGraphIdentity oldSchema = new(Guid.NewGuid(), Scope, Namespace, SchemaResourceKinds.Schema, "retired");
        private readonly SystemGraphIdentity newSchema = new(Guid.NewGuid(), Scope, Namespace, SchemaResourceKinds.Schema, "successor");
        private readonly SystemGraphIdentity consumer = new(Guid.NewGuid(), Scope, Namespace, DataSourceResourceKinds.DataSource, "source");
        private readonly SystemGraphIdentity query = new(Guid.NewGuid(), Scope, Namespace, DataSourceResourceKinds.DataSourceQuery, "query");
        private readonly BootstrapCompositionDependencyRevision oldPublication = new(Guid.NewGuid(), 1, "old-schema-publication", "1.0.0");
        private readonly BootstrapCompositionDependencyRevision newPublication = new(Guid.NewGuid(), 1, "new-schema-publication", "2.0.0");
        private readonly GraphFixture graph = new();
        private readonly ISystemGraphChangeReader reader;
        private bool rebound;

        public Fixture(string? oldShape = null)
        {
            reader = new SystemGraphQueryService([graph], graph, TimeProvider.System);
            graph.Observation = BuildObservation(Before, oldSchema, oldPublication, oldShape);
        }

        public string QueryRoot => SystemGraphIds.Publication(query.ResourceUid, "1.0.0");
        private string ConsumerRoot => SystemGraphIds.Definition(consumer.ResourceUid);
        private BootstrapCompositionDependencyRevision Before => new(consumer.ResourceUid, 4, "consumer-before", null);
        private BootstrapCompositionDependencyRevision After => new(consumer.ResourceUid, 5, "consumer-after", null);
        private BootstrapCompositionDependencyRevision Successor => new(newSchema.ResourceUid, 1, "successor-draft", null);

        public Task<SystemGraphChangeObservation> CaptureAsync(int maximumPaths = 200) => reader.CompareWithNeighborhoodsAsync(
            new(SystemGraphIds.Definition(oldSchema.ResourceUid), ConsumerRoot, MaximumPaths: maximumPaths),
            _ => rebound ? [ConsumerRoot, PublicationRoot(newSchema, newPublication)] : [ConsumerRoot], CancellationToken.None);

        public BootstrapSchemaMigrationImpactDelta Approve(SystemGraphChangeObservation before) =>
            TryApprove(before) ?? throw new AssertFailedException("The exact source impact could not be approved.");

        public BootstrapSchemaMigrationImpactDelta? TryApprove(SystemGraphChangeObservation before) =>
            BootstrapSchemaMigrationImpactDelta.Capture(before, oldSchema, consumer, Target(oldSchema, oldPublication), oldPublication,
                previousSchemaGeneration: 3, Before, SchemaHash);

        public bool Matches(BootstrapSchemaMigrationImpactDelta approval, SystemGraphChangeObservation after, bool wrongReceipt = false) =>
            approval.MatchesAfter(after, newSchema, Successor, Target(newSchema, newPublication), newPublication,
                wrongReceipt ? After with { ETag = "other-write" } : After);

        public void Rebind(string? drift = null)
        {
            rebound = true;
            graph.Observation = BuildObservation(After, newSchema, newPublication, drift);
        }

        private SystemGraphContribution BuildObservation(BootstrapCompositionDependencyRevision consumerRevision, SystemGraphIdentity bindingSchema,
            BootstrapCompositionDependencyRevision bindingPublication, string? drift = null)
        {
            const long oldSchemaGeneration = 3;
            var oldVersion = Publication(oldSchema, oldPublication, oldSchemaGeneration);
            var newVersion = Publication(newSchema, newPublication, Successor.Generation!.Value);
            var binding = new SystemGraphRelation(ConsumerRoot, PublicationRoot(bindingSchema, bindingPublication), "exact-dependency",
                "definition.dataset.outputSchema", "recorded-pin")
            { SelectedPublication = bindingPublication.Version, ExpectedHash = SchemaHash, ParentHash = SchemaHash };
            var retainedPin = new SystemGraphRelation(QueryRoot, oldVersion.Id, "exact-dependency", "definition.selection.schema", "recorded-pin")
            { SelectedPublication = oldPublication.Version, ExpectedHash = drift == "retained-pin" ? "another-hash" : SchemaHash };
            var queryToConsumer = new SystemGraphRelation(QueryRoot, ConsumerRoot, "dynamic-dependency", "definition.selection.source", "source-identity");
            var otherRelation = new SystemGraphRelation(ConsumerRoot, QueryRoot, "related-output");
            if (drift == "consumer-neighborhood") otherRelation = otherRelation with { Label = "changed" };
            List<SystemGraphNode> nodes =
            [
                Definition(oldSchema, oldSchemaGeneration, "old-draft"), oldVersion,
                Definition(consumer, consumerRevision.Generation, consumerRevision.ETag), new(QueryRoot, query, "publication")
            ];
            List<SystemGraphRelation> relations =
            [
                new(SystemGraphIds.Definition(oldSchema.ResourceUid), oldVersion.Id, "publication"), binding, retainedPin, queryToConsumer, otherRelation
            ];
            if (rebound)
            {
                var draft = Definition(newSchema, Successor.Generation, Successor.ETag);
                nodes.AddRange([draft, newVersion]);
                relations.Add(new(draft.Id, newVersion.Id, "publication"));
            }
            if (drift == "cycle") relations.Add(new(ConsumerRoot, QueryRoot, "exact-dependency"));
            if (drift == "unexpected-successor-use") relations.Add(new(QueryRoot, newVersion.Id, "exact-dependency"));
            if (drift == "unattested-old-neighborhood") relations.Add(new(QueryRoot, oldVersion.Id, "related-output"));
            return new(nodes, relations);
        }

        private static SystemGraphNode Definition(SystemGraphIdentity owner, long? generation, string? etag) =>
            new(SystemGraphIds.Definition(owner.ResourceUid), owner, "definition", new(Generation: generation, ETag: etag));

        private static SystemGraphNode Publication(SystemGraphIdentity owner, BootstrapCompositionDependencyRevision revision, long schemaGeneration) =>
            new(PublicationRoot(owner, revision), owner, "publication",
                new(Generation: schemaGeneration, ETag: revision.ETag, Publication: revision.Version, Hash: SchemaHash) { PublicationUid = revision.Uid });

        private static ResourceLifecycleTarget Target(SystemGraphIdentity owner, BootstrapCompositionDependencyRevision revision) =>
            new(revision.Uid, new(Scope, Namespace, SchemaResourceKinds.SchemaVersion,
                SchemaManagementService.VersionResourceName(owner.Name, revision.Version!)), revision.Version);

        private static string PublicationRoot(SystemGraphIdentity owner, BootstrapCompositionDependencyRevision revision) =>
            SystemGraphIds.Publication(owner.ResourceUid, revision.Version!);

        private sealed class GraphFixture : ISystemGraphContributor, ISystemGraphAuthorization
        {
            public string Family => "schema-migration";
            public SystemGraphContribution Observation { get; set; } = new([], []);

            public async IAsyncEnumerable<SystemGraphContribution> ReadAsync(ResourceScopeRef scope, [EnumeratorCancellation] CancellationToken cancellationToken)
            {
                await Task.CompletedTask;
                cancellationToken.ThrowIfCancellationRequested();
                if (scope == Scope) yield return Observation;
            }

            public Task<SystemGraphReadContext> GetContextAsync(CancellationToken cancellationToken) => Task.FromResult(
                new SystemGraphReadContext("workspace", [Scope], Hierarchy: [new(Scope, null)]));

            public Task<SystemGraphAccess> EvaluateAsync(SystemGraphIdentity identity, SystemGraphReadContext context, CancellationToken cancellationToken) =>
                Task.FromResult(new SystemGraphAccess(identity.OwnerScope == Scope, identity.OwnerScope == Scope));
        }
    }
}
