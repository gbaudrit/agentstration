using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    public async Task CanonicalNantesRebindsUpgradesAndRemovesWithTheSiblingCorpusIntact()
    {
        var source = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_REMOVAL_PACK");
        if (string.IsNullOrEmpty(source)) Assert.Inconclusive("Set AGENTSTRATION_TEST_NANTES_REMOVAL_PACK to the Nantes 1.0.3 source archive.");
        await InspectCanonicalNantesPlansAsync(provisionHindsight: true, useEmbeddedCatalogue: true,
            exerciseCorpus: true, lifecycleArchive: source);
    }

    private async Task AssertNantesLifecycleAsync(IServiceProvider native, RequestContext actor, TestClock clock,
        BootstrapProfileSelection initial, BootstrapDeclarativeExecution applicationA, BootstrapDeclarativeExecution applicationB,
        (RequestContext A, RequestContext B) readers, string source, CancellationToken token)
    {
        var fixture = native.GetRequiredService<NantesCorpusFixture>();
        var publishers = await CreateNantesWorkspaceActorsAsync(native, readers.A.TenantId, readers.A.WorkspaceId, readers.B.WorkspaceId,
            "publisher", [AuthorizationPermissions.ResourcesRead, AuthorizationPermissions.ResourcesWrite,
                AuthorizationPermissions.RunsRead, AuthorizationPermissions.RunsExecute, AuthorizationPermissions.ArtifactsInspect,
                AuthorizationPermissions.ArtifactsReadContent, AuthorizationPermissions.ArtifactsWrite], token);
        var ownerA = ResourceScopeRef.Workspace(readers.A.WorkspaceId);
        var ownerB = ResourceScopeRef.Workspace(readers.B.WorkspaceId);
        var flows = native.GetRequiredService<IFlowRepository>();
        var resources = native.GetRequiredService<IResourceStore>();
        var scopes = native.GetRequiredService<IRequestContextScopeFactory>();
        var deployments = native.GetRequiredService<PackDeploymentService>();
        var archive = applicationA.ApprovedPlan.PackDeployments!.Single().Archive;
        Assert.AreEqual("1.0.1", archive.Version);
        var storedA = await FlowPublicationsAsync(ownerA, "1.0.0");
        var projectionB = await ReadNantesCorpusAsync(native, publishers.B, readers.B,
            fixture.AddWorkspace(readers.B.WorkspaceId, "B"), token);
        var beforeB = await SiblingAsync();
        var next = await ExportNantesSuccessorAsync(native, ownerA, archive.Identity, source, clock, token);
        Assert.AreEqual(beforeB, await SiblingAsync(), "B after archive export and retention.");

        var switched = await AssertNantesVariantSuccessorsAsync(native, actor, initial, applicationA, applicationB, clock, token);
        Assert.AreEqual(beforeB, await SiblingAsync(), "B after A's fixed-release variant rebind.");
        var successorsA = await FlowPublicationsAsync(ownerA, "1.0.1");

        var management = native.GetRequiredService<BootstrapProfileManagementService>();
        var active = await deployments.GetAsync(ownerA, archive.Identity, token);
        Assert.IsNotNull(active);
        var reboundModels = active.Value.Definition.Active?.VariantModels;
        Assert.IsNotNull(reboundModels);
        Assert.HasCount(2, reboundModels);
        var reboundNames = reboundModels.Select(model => model.Selected.Name).ToArray();
        var selected = initial with
        {
            Variant = "foundry",
            Composition = initial.Composition! with { Profiles = [Select(next, "nantes"), Select(next, "qualification-marker")] },
            DeclarativePlanOptions = initial.DeclarativePlanOptions! with { PackUpgrade = new(active.Value.Uid, archive) },
            Inputs = [new("qualification-marker", "Agentstration:Bootstrap:Parameters:NantesQualificationUpgradeModel", "literal",
                JsonSerializer.SerializeToElement("fixture-tool-chat"))]
        };
        var preview = await management.PreviewAsync(selected, actor.PrincipalId, token);
        ReportPlan("A/Foundry upgrade after variant rebind", preview);
        var plan = preview.DeclarativePlan!;
        Assert.IsTrue(plan.CanApprove, string.Join(", ", plan.Issues.Select(issue => issue.Code)));
        var upgrade = plan.PackDeployments!.Single().Upgrade!;
        Assert.AreEqual(switched.ApplicationId, upgrade.ActiveApplicationUid);
        Assert.HasCount(2, upgrade.ActiveProfiles);
        CollectionAssert.AreEquivalent(new[] { NantesUpgradeModel, "nantes-qualification-draft-storage", "nantes-qualification-store-profile-draft" },
            plan.Actions.Where(action => action.Kind == BootstrapDeclarativeActionKind.Create).Select(action => action.Resource?.Name).ToArray());
        var storage = plan.Actions.Single(action => action.Resource?.Name == "nantes-qualification-draft-storage");
        var draft = plan.Actions.Single(action => action.Resource?.Name == "nantes-qualification-store-profile-draft");
        Assert.IsFalse(draft.Deferred);
        CollectionAssert.Contains(draft.DependsOn.ToArray(), storage.Id);

        var application = await management.StartAsync(NantesApproval(selected, preview), actor.PrincipalId, token);
        for (var remaining = plan.Actions.Count + 1; remaining > 0 && application.Definition.Status == BootstrapApplicationStatus.Running; remaining--)
        {
            Assert.IsTrue(await management.ProcessNextAsync(token));
            application = await management.GetApplicationAsync(application.Name, actor.PrincipalId, token)
                ?? throw new AssertFailedException("The approved upgrade journal disappeared.");
        }
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Definition.Status, application.Definition.Error);
        var applied = application.Definition.DeclarativeExecution!;
        var afterUpgrade = await deployments.GetAsync(ownerA, archive.Identity, token);
        Assert.AreEqual(applied.ApplicationId, afterUpgrade?.Value.Definition.Active?.ApplicationId);
        Assert.AreEqual("foundry", afterUpgrade?.Value.Definition.Active?.Variant);
        Assert.AreEqual(next.Archive.Version, afterUpgrade?.Value.Definition.Active?.Release.Version);
        Assert.HasCount(2, afterUpgrade!.Value.Definition.Active!.Profiles);
        CollectionAssert.AreEquivalent(reboundNames,
            (afterUpgrade.Value.Definition.Active.VariantModels ?? []).Select(model => model.Selected.Name).ToArray());
        Assert.AreEqual(beforeB, await SiblingAsync(), "B after A's approved archive upgrade.");

        var projectionA = await ReadNantesCorpusAsync(native, publishers.A, readers.A,
            fixture.AddWorkspace(readers.A.WorkspaceId, "A", reboundNames), token);
        var corpusA = await SnapshotNantesStoreAsync(native, readers.A, projectionA, token);
        await AssertNantesOrderedRemovalAsync(native, actor, clock, applied, applicationB, expectSiblingDrafts: false, token);
        Assert.AreEqual(corpusA, await SnapshotNantesStoreAsync(native, readers.A, projectionA, token));
        Assert.AreEqual(beforeB, await SiblingAsync(), "B after A's approved reverse-order definition removal.");
        Assert.AreEqual(storedA, await FlowPublicationsAsync(ownerA, "1.0.0"));
        Assert.AreEqual(successorsA, await FlowPublicationsAsync(ownerA, "1.0.1"));
        TestContext.WriteLine($"Nantes A retained both workflow publications and its corpus after rebind, {archive.Version} → {next.Archive.Version} upgrade and ordered removal. B retained its release, bindings and corpus at every step.");

        async Task<string> FlowPublicationsAsync(ResourceScopeRef owner, string version)
        {
            using var system = scopes.PushSystem();
            var publications = new List<string>();
            foreach (var name in new[] { "nantes-classification", "nantes-classification-projection" })
            {
                var publication = await flows.GetVersionExactAsync(owner, new FlowId(name, NantesNamespace), version, token);
                Assert.IsNotNull(publication);
                publications.Add($"{name}@{publication.Value.Version}:{publication.ETag}:{publication.Value.DefinitionHash}");
            }
            return string.Join("|", publications);
        }

        async Task<string> SiblingAsync()
        {
            using var sibling = scopes.Push(actor with { WorkspaceId = readers.B.WorkspaceId });
            var deployment = await deployments.GetAsync(ownerB, archive.Identity, token);
            Assert.IsNotNull(deployment);
            Assert.AreEqual(archive.Version, deployment.Value.Definition.Active?.Release.Version);
            Assert.AreEqual(applicationB.ApplicationId, deployment.Value.Definition.Active?.ApplicationId);
            var stamps = new List<string>();
            foreach (var (kind, name) in new (string Kind, string Name)[]
            {
                (AgentResourceKinds.Agent, "nantes-corpus-classe"),
                (AgentResourceKinds.Agent, "nantes-item-classifier"),
                (ModelResourceKinds.ModelProfile, "nantes-tool-chat"),
                (ModelResourceKinds.ModelProfile, "nantes-json-classifier"),
                (ProjectionKinds.Projection, "nantes-classified-records"),
                (KnowledgeKinds.Binding, "nantes-metropole-knowledge-local")
            })
            {
                var found = await resources.GetExactAsync<NantesUpgradeSnapshot>(new(ownerB, NantesNamespace, kind, name), token);
                Assert.IsNotNull(found, $"Missing B resource {kind}/{name}.");
                stamps.Add($"{kind}/{name}:{found.Value.Uid}:{found.Value.Generation}:{found.ETag}");
            }
            using (scopes.PushSystem())
            {
                var connection = await resources.GetExactAsync<ConnectedServiceResource>(new(ResourceScopeRef.Instance,
                    ResourceNamespace.Default, ConnectedServiceResourceKinds.ConnectedService, "nantes-alertes-postgresql"), token);
                Assert.IsNotNull(connection);
                stamps.Add($"Instance/{connection.Value.Name}:{connection.Value.Uid}:{connection.Value.Generation}:{connection.ETag}");
            }
            return JsonSerializer.Serialize(new
            {
                deployment.ETag,
                Stamps = stamps,
                Flows = await FlowPublicationsAsync(ownerB, "1.0.0"),
                Corpus = await SnapshotNantesStoreAsync(native, readers.B, projectionB, token)
            });
        }
    }

    private async Task<PackAvailableVersion> ExportNantesSuccessorAsync(IServiceProvider native, ResourceScopeRef owner,
        PackIdentity identity, string path, TestClock clock, CancellationToken token)
    {
        const string release = "1.0.3";
        const string fileName = "nantes-1.0.3.pack.zip";
        var artifacts = native.GetRequiredService<IPackArtifactStore>();
        var source = await artifacts.SaveAsync(await File.ReadAllBytesAsync(path, token), fileName, token);
        Assert.AreEqual(NantesRemovalArchiveDigest, $"sha256:{source.Sha256}");
        var project = await native.GetRequiredService<IResourceStore>().PutExactAsync(owner, new PackProjectResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = PackAuthoringKinds.PackProject,
            Metadata = new() { Name = Guid.NewGuid().ToString("N") },
            Definition = new()
            {
                Publisher = identity.Publisher,
                PackName = identity.Name,
                Version = release,
                SourceKind = PackProjectSourceKind.Fork,
                SourceArtifact = source,
                DisplayName = "Nantes qualification",
                CreatedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow()
            }
        }, null, true, token);
        var authoring = native.GetRequiredService<PackAuthoringService>();
        var build = await authoring.BuildAsync(project.Value.Uid, token);
        Assert.IsTrue(build.Value.Definition.PortableProfile);
        var digest = $"sha256:{build.Value.Definition.Artifact.Sha256}";
        var imports = native.GetRequiredService<PackImportService>();
        await using var previewStream = await authoring.OpenBuildAsync(project.Value.Uid, build.Value.Uid, token);
        var preview = await imports.PreviewArchiveAsync(previewStream, fileName, token);
        Assert.AreEqual(PackImportValidation.Ready, preview.Validation);
        Assert.AreEqual(digest, preview.Proof.Archive.ArchiveDigest);
        Assert.AreEqual(release, preview.Proof.Archive.Version);
        Assert.HasCount(2, preview.Profiles);
        await using var exported = await authoring.OpenBuildAsync(project.Value.Uid, build.Value.Uid, token);
        var imported = await imports.ImportArchiveAsync(exported, fileName, digest, token);
        Assert.AreEqual(preview.Proof.Archive, imported.Proof.Archive);
        Assert.IsFalse(imported.AlreadyImported);
        var version = await imports.ReadRetainedVersionAsync(imported.Proof.Archive, token);
        Assert.IsNotNull(version);
        TestContext.WriteLine($"Built, exported and imported Nantes {release} {digest} with both exact profile pins.");
        return version;
    }

    private static async Task<string> SnapshotNantesStoreAsync(IServiceProvider native, RequestContext reader,
        KnowledgeProjectionResource projection, CancellationToken token)
    {
        const string name = "nantes-classified-records";
        using var caller = native.GetRequiredService<IRequestContextScopeFactory>().Push(reader);
        var owner = ResourceScopeRef.Workspace(reader.WorkspaceId);
        var store = await native.GetRequiredService<StoreService>().GetAsync(owner, NantesNamespace, name, token);
        var producer = store.Value.Producers.Single();
        Assert.IsNotNull(producer.Publication);
        Assert.AreEqual(projection.Uid, producer.Publication.ExecutionUid);
        Assert.IsNotNull(projection.SnapshotName);
        var snapshot = await native.GetRequiredService<IResourceStore>().GetExactAsync<KnowledgeSnapshotResource>(
            new(owner, projection.Namespace, KnowledgeResourceKinds.KnowledgeSnapshot, projection.SnapshotName), token);
        Assert.IsNotNull(snapshot);
        var publication = snapshot.Value.Artifacts.Select(artifact => artifact.Content?.Store).OfType<StoreMaterializationReference>()
            .DistinctBy(value => value.PublicationId).Single();
        Assert.IsTrue(producer.Publication.References(publication.PublicationId, publication.PublicationDigest));
        var consumer = new StorageResolutionContext(owner, new(NantesNamespace, ProjectionKinds.Projection, name));
        var documents = native.GetRequiredService<IStorePublicationQuery>();
        var model = await documents.DescribeAsync(publication, consumer, token);
        var profile = await documents.ValidateQueryAsync(new(publication.Address, publication.StoreUid, publication.ModelRevisionUid),
            publication.EntitySetUid, EmptyCorpusInput, null, token);
        var query = new StorageDocumentQuery(Guid.NewGuid().ToString("N"), profile, EmptyCorpusInput, 10);
        var page = await documents.QueryAsync(publication, consumer, query, token);
        Assert.IsNull(page.Cursor);
        Assert.HasCount(2 * NantesCorpusFixture.SourceRecordCount, page.Documents);
        return JsonSerializer.Serialize(new
        {
            store.ETag,
            store.Value.Uid,
            store.Value.Generation,
            SnapshotETag = snapshot.ETag,
            Producer = producer,
            Model = model.SchemaDigest,
            Documents = page.Documents.OrderBy(document => document.Id, StringComparer.Ordinal)
        });
    }
}
