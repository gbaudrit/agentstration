using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity;
using Agentstration.Infrastructure.Schemas;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class BootstrapUnlistTests
{
    [TestMethod]
    [DataRow("object", false, false, BootstrapSchemaMigrationStatus.Compatible)]
    [DataRow("array", false, false, BootstrapSchemaMigrationStatus.Incompatible)]
    [DataRow("object", true, false, BootstrapSchemaMigrationStatus.Unverified)]
    [DataRow("array", false, true, BootstrapSchemaMigrationStatus.Incompatible)]
    [DataRow("object", true, true, BootstrapSchemaMigrationStatus.Unverified)]
    public async Task ReplacementPreviewsAnExactDataSourceSchemaCandidateWithoutApprovingAMutation(string successorSchemaType,
        bool changeSnapshotEvidence, bool applyRebind, BootstrapSchemaMigrationStatus expectedStatus)
    {
        using var root = new TestDatabase { IncludeDataSourceGraph = true, ApplyDataSourceMigration = applyRebind };
        await using var host = root.Open();
        var (schemas, schema, publication, _) = await root.SeedSchemaVersionsAsync(host);
        var (source, query) = await SeedSchemaMigrationConsumersAsync(host, schemas, publication.Value, changeSnapshotEvidence);
        var owner = publication.Value.ScopeRef!.Value;
        var predecessor = new ResourceLifecycleTarget(schema.Value.Uid, new(owner, schema.Value.Namespace, schema.Value.Kind, schema.Value.Name));
        var consumer = new ResourceLifecycleTarget(source.Value.Uid, new(owner, source.Value.Namespace, source.Value.Kind, source.Value.Name));
        var migration = new BootstrapSchemaMigrationRequest(SchemaPublicationTarget(publication.Value), consumer) { ApplyRebind = applyRebind };
        var ordinary = await root.ReplacementAsync(predecessor, successorPublicationVersion: "3.0.0", schemaType: successorSchemaType);
        var selection = ordinary with
        {
            DeclarativePlanOptions = ordinary.DeclarativePlanOptions! with
            { MaximumEffects = applyRebind ? 4 : 3, Replace = ordinary.DeclarativePlanOptions.Replace! with { SchemaMigration = migration } }
        };
        var worker = root.CreateWorker(host, nativeGraph: true, replacement: true);

        var preview = await worker.PreviewAsync(selection, root.Actor, default);
        var plan = preview.DeclarativePlan!;
        var assessment = plan.Actions.Single(action => action.Kind == BootstrapDeclarativeActionKind.Unlist).Unlist?.SchemaMigration;
        Assert.IsNotNull(assessment);
        Assert.AreEqual(migration, assessment.Selection);
        Assert.AreEqual(expectedStatus, assessment.Status);
        Assert.AreEqual(publication.ETag, assessment.PreviousRevision?.ETag);
        Assert.AreEqual(publication.Value.DefinitionHash, assessment.PreviousDefinitionHash);
        Assert.AreEqual(changeSnapshotEvidence ? null : source.ETag, assessment.ConsumerRevision?.ETag);
        Assert.AreEqual("3.0.0", assessment.SuccessorVersion);
        Assert.AreEqual(expectedStatus != BootstrapSchemaMigrationStatus.Incompatible,
            assessment.SuccessorDefinitionHash == publication.Value.DefinitionHash);
        var pinned = assessment.PinnedPublications.Single();
        Assert.AreEqual("fixed-publication", pinned.Assessment);
        Assert.AreEqual(SystemGraphIds.Publication(query.Value.QueryUid, query.Value.Version), pinned.Nodes[^1]);

        Assert.IsFalse(plan.CanApprove);
        Assert.IsFalse(plan.Actions.Any(action => action.Kind == BootstrapDeclarativeActionKind.Update));
        var refusalCode = applyRebind ? "bootstrap_replacement_schema_migration_unverified" : "bootstrap_replacement_schema_migration_preview_only";
        Assert.IsTrue(plan.Issues.Any(issue => issue.BlocksApproval && issue.Code == refusalCode));
        var refusal = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            worker.StartAsync(ReplacementRequest(selection, preview.Digest), root.Actor, default));
        Assert.AreEqual("bootstrap_plan_blocked", refusal.Message);
        Assert.IsFalse(await worker.ProcessNextAsync(default));

        var replacementOnly = await worker.PreviewAsync(ordinary, root.Actor, default);
        Assert.IsTrue(replacementOnly.DeclarativePlan!.CanApprove);
        Assert.AreNotEqual(preview.Digest, replacementOnly.Digest);
        Assert.AreEqual(0, root.SchemaCreates);
        Assert.AreEqual(0, root.SchemaPublications);
        Assert.AreEqual(0, root.Writes);
    }

    private static async Task<(StoredResource<DataSourceResource> Source, StoredResource<DataSourceQueryVersionResource> Query)>
        SeedSchemaMigrationConsumersAsync(IServiceProvider host, SchemaManagementService schemas, SchemaVersionResource publication,
            bool changeSnapshotEvidence, DatasetOperationFixture? nativeOperation = null)
    {
        using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
        var store = host.GetRequiredService<IResourceStore>();
        var owner = publication.ScopeRef!.Value;
        var ns = publication.Namespace;
        var binding = new SchemaBinding { Reference = new() { Name = publication.SchemaName, Version = publication.Version } };
        var resolver = new ManagementSchemaBindingResolver(schemas, new(host.GetRequiredService<IResourceScopeResolver>()),
            new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]));
        var snapshot = await resolver.ResolveAsync("$.dataset.outputSchema", binding, new(owner, ns, SchemaFormatIds.JsonSchema), default);
        var operation = new ConnectedServiceOperationRevisionReference(new(owner, ns, "ConnectedServiceOperation", "read"),
            Guid.NewGuid(), 1, "fixture");
        var empty = JsonSerializer.SerializeToElement(new { });
        var source = await store.PutExactAsync(owner, new DataSourceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSource,
            ScopeRef = owner,
            Metadata = new() { Namespace = ns, Name = "dataset" },
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Dataset",
                Configuration = empty,
                Dataset = new(null, new(), nativeOperation?.Acquisition ?? new(operation, empty))
                {
                    Lifecycle = new() { AllowDirect = true },
                    OutputSchemaBinding = binding,
                    OutputSchemaSnapshot = changeSnapshotEvidence ? snapshot with { DefinitionHash = "mismatched" } : snapshot
                }
            }
        }, null, true, default);
        var query = await store.CreateImmutableAsync(new DataSourceQueryVersionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceQueryVersion,
            ScopeRef = owner,
            Metadata = new() { Namespace = ns, Name = "pinned-query-version" },
            Generation = 1,
            QueryUid = Guid.NewGuid(),
            QueryName = "pinned-query",
            QueryGeneration = 1,
            Version = "1.0.0",
            DefinitionDigest = "definition",
            ContractDigest = "contract",
            PublishedAt = DateTimeOffset.UnixEpoch,
            Definition = new()
            {
                DisplayName = "Pinned query",
                Query = empty,
                Selection = new()
                {
                    Source = new(source.Value.Name, owner, ns),
                    SourceUid = source.Value.Uid,
                    AcquisitionScope = owner,
                    Contract = new(new("query-profile", "1.0.0", "json", "model"), snapshot.Source,
                        snapshot.SchemaUid, snapshot.DefinitionHash, snapshot.ParentDefinitionHash)
                }
            }
        }, default);
        return (source, query);
    }

    private sealed partial class TestDatabase
    {
        public bool IncludeDataSourceGraph { get; init; }
    }
}
