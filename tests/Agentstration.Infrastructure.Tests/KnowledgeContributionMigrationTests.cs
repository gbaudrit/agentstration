using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSpaces;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class KnowledgeMetadataTests
{
    [TestMethod]
    [TestCategory("Component")]
    public async Task ContributionQueryValidatesBeforePreparationAndDescribeKeepsTheExactModel()
    {
        var f = new Fixture(artifacts: 2, structured: true);
        using var scope = f.Push();
        var owner = f.Source.ScopeRef!.Value;
        var alerts = ContributionInput("alertes", Guid.NewGuid());
        var news = ContributionInput("actualites", Guid.NewGuid());
        var scopeOperations = new Mock<IResourceScopeOperations>(MockBehavior.Loose);
        scopeOperations.Setup(value => value.DefaultScopeRef(DataSpaceResourceKinds.DataSpace)).Returns(owner);
        var policy = new Mock<IResourceAccessPolicyService>(MockBehavior.Loose);
        var spaces = new DataSpaceService(f.Store, scopeOperations.Object, null!, null!, policy.Object, null!, f.Context, Mock.Of<Agentstration.Identity.Contracts.IScopedAuthorizationService>(), [], f.Clock);
        var validator = new DataSpacePublicationQuery(spaces, null!, new());
        var gateway = new Mock<IDataSpacePublicationQuery>(MockBehavior.Loose);
        var empty = JsonSerializer.SerializeToElement(new { });
        var alertArtifact = AddContributionModel(alerts, "titre", "debut", f.Snapshot.Artifacts[0]);
        var newsArtifact = AddContributionModel(news, "title", "publishedAt", f.Snapshot.Artifacts[1]);
        var source = f.Source with
        {
            Definition = f.Source.Definition with { DataSources = [Binding(alerts), Binding(news)] },
            Composition = new() { ProjectionFlow = f.Snapshot.ProjectionFlow, DataSources = [Pin(alerts, alertArtifact), Pin(news, newsArtifact)], DependencyHash = "pinned" }
        };
        f.Store.Add(source);
        f.Store.Add(f.Observed with { ActiveSnapshotName = null, ActiveSnapshotUid = null });
        var access = f.CreateAccess(documents: gateway.Object);

        var invalid = await Assert.ThrowsExactlyAsync<KnowledgeAccessException>(() => access.QueryDocumentsAsync(f.Id, new()
        {
            Contribution = newsArtifact.Contribution,
            Query = JsonSerializer.Deserialize<JsonElement>("""{"$filter":"eq(true)"}""")
        }, default));
        Assert.AreEqual("invalid_query", invalid.Code);
        Assert.IsTrue(invalid.IsPublicDiagnostic);
        Assert.Contains("$filter", invalid.Message);
        Assert.IsEmpty(await f.Projections.ListAsync(f.Id, default));
        Assert.AreEqual(0, f.Store.Writes);

        var snapshot = f.Snapshot with { ProjectionInputs = [alerts, news], Artifacts = [alertArtifact, newsArtifact] };
        f.Store.Add(snapshot);
        f.Store.Add(f.Observed);
        f.Store.Add(new KnowledgeToolExposureVersion
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeToolExposureVersion,
            Metadata = new() { Name = "published-contributions" },
            ScopeRef = owner,
            SourceUid = source.Uid,
            DisplayName = source.Definition.DisplayName,
            Version = "1.0.0",
            Proposal = new()
            {
                SourceUid = source.Uid,
                SourceGeneration = source.Generation,
                Digest = "proposal",
                ToolSetName = "knowledge",
                Tools = [QueryTool(alertArtifact.Contribution!), QueryTool(newsArtifact.Contribution!)]
            }
        });
        foreach (var (artifact, label, date, foreign) in new[]
        {
            (alertArtifact, "titre", "debut", "title"),
            (newsArtifact, "title", "publishedAt", "titre")
        })
        {
            var selection = artifact.Contribution!;
            var detail = await access.DescribeAsync(f.Id, new("published-contributions", snapshot.Name, Input: selection.BindingName), default);
            var contribution = detail.Contributions.Single();
            Assert.AreEqual(selection, contribution.Selection);
            Assert.AreEqual(artifact.Content!.DataSpace!.EntitySetUid, contribution.Publications.Single().EntitySetUid);
            var schema = contribution.RecordSchemas.Single().GetProperty("properties");
            Assert.IsTrue(schema.TryGetProperty(label, out _));
            Assert.IsFalse(schema.TryGetProperty(foreign, out _));
            Assert.AreEqual("date-time", schema.GetProperty(date).GetProperty("format").GetString());

            var unknown = await Assert.ThrowsExactlyAsync<KnowledgeAccessException>(() => access.QueryDocumentsAsync(f.Id, new()
            {
                SnapshotId = snapshot.Name,
                Contribution = selection,
                Query = JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["$select"] = foreign })
            }, default));
            Assert.AreEqual("invalid_query", unknown.Code);
            Assert.IsTrue(unknown.IsPublicDiagnostic);
            Assert.Contains("$select", unknown.Message);
        }
        Assert.AreEqual(0, f.Store.Writes);
        gateway.Verify(port => port.QueryAsync(It.IsAny<DataSpaceMaterializationReference>(), It.IsAny<StorageResolutionContext>(),
            It.IsAny<StorageDocumentQuery>(), default, null), Times.Never());

        KnowledgeSnapshotArtifact AddContributionModel(KnowledgeProjectionInputEvidence input, string label, string date, KnowledgeSnapshotArtifact artifact)
        {
            var model = JsonSerializer.Deserialize<JsonElement>($$$"""
                {"$Version":"4.01","$EntityContainer":"Fixture.Container","Fixture":{
                    "Record":{"$Kind":"EntityType","$Key":["id"],"id":{"$Nullable":false},
                        "{{{label}}}":{},"{{{date}}}":{"$Type":"Edm.DateTimeOffset"}},
                    "Container":{"$Kind":"EntityContainer","Records":{"$Collection":true,"$Type":"Fixture.Record"}}
                }}
                """);
            var address = new ScopedResourceAddress(owner, ResourceNamespace.Default, DataSpaceResourceKinds.DataSpace, input.BindingName);
            var content = artifact.Content!;
            var publication = content.DataSpace! with
            {
                Address = address,
                DataSpaceUid = Guid.NewGuid(),
                ModelRevisionUid = Guid.NewGuid(),
                EntitySetUid = Guid.NewGuid(),
                ModelDigest = AscStructuredEvidence.Digest(model)
            };
            var revision = new DataSpaceModelRevision(publication.ModelRevisionUid, "1.0.0",
                new("/model", "csdl-json", "4.01", model, publication.ModelDigest), [new(publication.EntitySetUid, "Records")], f.Clock.GetUtcNow());
            f.Store.Add(new DataSpaceResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = address.Kind,
                Metadata = new() { Name = address.Name },
                ScopeRef = owner,
                Uid = publication.DataSpaceUid,
                Generation = 1,
                Definition = new(input.BindingName, content.Target.Storage),
                ModelRevisions = [revision]
            });
            policy.Setup(port => port.EvaluateAsync(new(publication.DataSpaceUid, owner, address.Namespace, address.Kind, 1),
                owner, ResourceAccessAction.Use, default)).ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));
            var pin = new DataSpaceReference(address, publication.DataSpaceUid, publication.ModelRevisionUid);
            gateway.Setup(port => port.ValidateQueryAsync(pin, publication.EntitySetUid, It.IsAny<JsonElement>(), null, default))
                .Returns((DataSpaceReference reference, Guid set, JsonElement query, StorageQueryProfilePin? profile, CancellationToken token) =>
                    validator.ValidateQueryAsync(reference, set, query, profile, token));
            gateway.Setup(port => port.DescribeRetainedModelAsync(publication, new(owner, f.Source.Address), default))
                .Returns(async () =>
                {
                    var schema = await validator.DescribeRecordSchemaAsync(pin, publication.EntitySetUid, default);
                    var profile = await validator.ValidateQueryAsync(pin, publication.EntitySetUid, empty, null, default);
                    return new StorageDocumentDescription(new(true, false, false, true, true, [new(profile.Id, profile.Version, profile.Encoding)]),
                        new(Query: true), [profile], schema, publication.ModelDigest);
                });
            return artifact with { Contribution = new(input.BindingName, input.DataSourceUid), Content = content with { DataSpace = publication } };
        }

        static KnowledgeToolProposal QueryTool(KnowledgeContributionSelection selection) => new()
        {
            Route = selection.BindingName + ".query",
            DefinitionName = selection.BindingName + "-query",
            DisplayName = selection.BindingName,
            Description = "Query this contribution.",
            Operation = KnowledgeSourceOperation.StructuredQuery,
            Contribution = selection,
            InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }),
            ContractDigest = "contract"
        };

        static ResolvedKnowledgeDataSourceBinding Pin(KnowledgeProjectionInputEvidence input, KnowledgeSnapshotArtifact artifact)
        {
            var publication = artifact.Content!.DataSpace!;
            return new()
            {
                BindingName = input.BindingName,
                DataSourceUid = input.DataSourceUid,
                DataSourceName = input.DataSourceName,
                DataSourceNamespace = input.DataSourceNamespace,
                DataSourceScopeRef = input.DataSourceScopeRef,
                DataSourceGeneration = input.DataSourceGeneration,
                DataSpace = new(publication.Address, publication.DataSpaceUid, publication.ModelRevisionUid),
                EntitySetUid = publication.EntitySetUid
            };
        }

        static KnowledgeDataSourceBinding Binding(KnowledgeProjectionInputEvidence input) =>
            new() { Name = input.BindingName, DataSource = new(input.DataSourceName, input.DataSourceScopeRef) };
    }
}
