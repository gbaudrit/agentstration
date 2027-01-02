using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class BootstrapUnlistTests
{
    private static readonly ScopedResourceAddress Successor = new(ResourceScopeRef.Instance,
        ResourceNamespace.Default, SchemaResourceKinds.Schema, "successor");

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplacementResumesNativeCreateBeforeWithdrawingThePredecessor(bool changePredecessorAfterCreate)
    {
        using var root = new TestDatabase();
        ResourceLifecycleTarget predecessor;
        string predecessorETag;
        string name;
        string fingerprint;
        StoredResource<SchemaResource> successor;
        await using (var host = root.Open())
        {
            (predecessor, predecessorETag) = await SeedAsync(host);
            var service = root.CreateWorker(host, nativeGraph: true, replacement: true, loseCreationReceipt: true);
            var selection = await root.ReplacementAsync(predecessor);
            var preview = await service.PreviewAsync(selection, root.Actor, default);
            var plan = preview.DeclarativePlan!;
            Assert.IsTrue(plan.CanApprove);
            Assert.AreEqual(BootstrapDeclarativeActionKind.Create, plan.Actions[0].Kind);
            Assert.AreEqual(Successor, plan.Actions[0].Manifest?.Target);
            Assert.AreEqual(BootstrapDeclarativeActionKind.Unlist, plan.Actions[1].Kind);
            Assert.AreEqual(plan.Actions[0].Id, plan.Actions[1].DependsOn.Single());
            Assert.AreEqual(plan.Actions[0].Id, plan.Actions[1].Unlist?.SuccessorActionId);
            Assert.IsNull(await ReadSuccessorAsync(host));
            var application = await service.StartAsync(ReplacementRequest(selection, plan.Fingerprint), root.Actor, default);
            name = application.Name;
            fingerprint = plan.Fingerprint;
            Assert.IsTrue(await service.ProcessNextAsync(default));
            var interrupted = await ReadExecutionAsync(service, name, root.Actor);
            Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, interrupted.Steps[0].State);
            Assert.IsNull(interrupted.Steps[0].Receipt);
            Assert.AreEqual(BootstrapDeclarativeStepState.Pending, interrupted.Steps[1].State);
            Assert.IsTrue(await IsListedAsync(host, predecessor));
            successor = (await ReadSuccessorAsync(host))!;
            Assert.IsNotNull(successor);
        }

        await using var reopened = root.Open();
        if (changePredecessorAfterCreate) await ChangeSchemaAsync(reopened, predecessor.Address);
        var resumed = root.CreateWorker(reopened, nativeGraph: true, replacement: true);
        Assert.IsNotNull(await resumed.ResumeDeclarativeAsync(name, new(fingerprint), root.Actor, default));
        Assert.IsTrue(await resumed.ProcessNextAsync(default));
        var checkpoint = await ReadExecutionAsync(resumed, name, root.Actor);
        Assert.AreEqual(successor.Value.Uid, checkpoint.Steps[0].Receipt?.Revision?.Uid);
        Assert.AreEqual(successor.ETag, checkpoint.Steps[0].Receipt?.Revision?.ETag);
        Assert.AreEqual(BootstrapDeclarativeStepState.Pending, checkpoint.Steps[1].State);
        Assert.IsTrue(await IsListedAsync(reopened, predecessor));

        Assert.IsTrue(await resumed.ProcessNextAsync(default));
        Assert.IsFalse(await resumed.ProcessNextAsync(default));
        var completed = await ReadExecutionAsync(resumed, name, root.Actor);
        Assert.AreEqual(successor.ETag, completed.Steps[0].Receipt?.Revision?.ETag);
        Assert.AreEqual(successor.ETag, (await ReadSuccessorAsync(reopened))?.ETag);
        Assert.AreEqual(1, root.SchemaCreates);
        if (changePredecessorAfterCreate)
        {
            Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, completed.Steps[1].State);
            Assert.IsNull(completed.Steps[1].Receipt);
            Assert.IsTrue(await IsListedAsync(reopened, predecessor));
            Assert.AreEqual(0, root.Writes);
            return;
        }
        Assert.AreEqual(predecessor.Uid, completed.Steps[1].Receipt?.Revision?.Uid);
        Assert.AreEqual(predecessorETag, completed.Steps[1].Receipt?.Revision?.ETag);
        Assert.IsFalse(await IsListedAsync(reopened, predecessor));
        Assert.AreEqual(1, root.Writes);
    }

    [TestMethod]
    public async Task ReplacementRejectsAnAddedInputAndAProfileThatPublishesTheSuccessor()
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (predecessor, _) = await SeedAsync(host);
        var service = root.CreateWorker(host, nativeGraph: true, replacement: true);
        var selection = await root.ReplacementAsync(predecessor);
        var preview = await service.PreviewAsync(selection, root.Actor, default);
        var changed = ReplacementRequest(selection, preview.Digest) with
        {
            Inputs = [new("replacement", "Agentstration:Bootstrap:Parameters:Sample", "literal", JsonSerializer.SerializeToElement("sample"))]
        };
        var inputError = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.StartAsync(changed, root.Actor, default));
        Assert.AreEqual("bootstrap_replacement_selection_invalid", inputError.Message);

        selection = await root.ReplacementAsync(predecessor, publish: true);
        var publicationError = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(selection, root.Actor, default));
        Assert.AreEqual("bootstrap_replacement_successor_invalid", publicationError.Message);
        Assert.IsNull(await ReadSuccessorAsync(host));
        Assert.IsTrue(await IsListedAsync(host, predecessor));
        Assert.AreEqual(0, root.SchemaCreates);
        Assert.AreEqual(0, root.Writes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplacementStopsBeforeCreateOnOldRevisionOrApprovedProfileDrift(bool changeProfile)
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (predecessor, _) = await SeedAsync(host);
        var service = root.CreateWorker(host, nativeGraph: true, replacement: true);
        var selection = await root.ReplacementAsync(predecessor);
        var preview = await service.PreviewAsync(selection, root.Actor, default);
        var application = await service.StartAsync(ReplacementRequest(selection, preview.Digest), root.Actor, default);
        if (changeProfile)
            await File.AppendAllTextAsync(root.SuccessorPath, "# changed after approval\n");
        else
            await ChangeSchemaAsync(host, predecessor.Address);

        Assert.IsTrue(await service.ProcessNextAsync(default));
        var stopped = await ReadExecutionAsync(service, application.Name, root.Actor);
        Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, stopped.Steps[0].State);
        Assert.AreEqual(BootstrapDeclarativeStepState.Pending, stopped.Steps[1].State);
        Assert.IsNull(await ReadSuccessorAsync(host));
        Assert.IsTrue(await IsListedAsync(host, predecessor));
        Assert.AreEqual(0, root.SchemaCreates);
        Assert.AreEqual(0, root.Writes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ChangedSuccessorBlocksRetirementOrReconciliation(bool loseRetirementReceipt)
    {
        using var root = new TestDatabase();
        string applicationId;
        string fingerprint;
        ResourceLifecycleTarget predecessor;
        await using (var host = root.Open())
        {
            (predecessor, _) = await SeedAsync(host);
            var service = root.CreateWorker(host, loseRetirementReceipt, nativeGraph: true, replacement: true);
            var selection = await root.ReplacementAsync(predecessor);
            fingerprint = (await service.PreviewAsync(selection, root.Actor, default)).Digest;
            applicationId = (await service.StartAsync(ReplacementRequest(selection, fingerprint), root.Actor, default)).Name;
            Assert.IsTrue(await service.ProcessNextAsync(default));
            Assert.AreEqual(BootstrapDeclarativeStepState.Committed, (await ReadExecutionAsync(service, applicationId, root.Actor)).Steps[0].State);
            Assert.IsTrue(await IsListedAsync(host, predecessor));
            if (loseRetirementReceipt)
            {
                Assert.IsTrue(await service.ProcessNextAsync(default));
                Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, (await ReadExecutionAsync(service, applicationId, root.Actor)).Steps[1].State);
            }
            await ChangeSchemaAsync(host, Successor);
            if (!loseRetirementReceipt)
            {
                Assert.IsTrue(await service.ProcessNextAsync(default));
                var blocked = await ReadExecutionAsync(service, applicationId, root.Actor);
                Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, blocked.Steps[1].State);
                Assert.AreEqual("bootstrap_replacement_successor_changed", blocked.Steps[1].Code);
                Assert.IsTrue(await IsListedAsync(host, predecessor));
                Assert.AreEqual(0, root.Writes);
                return;
            }
        }

        await using var reopened = root.Open();
        var resumed = root.CreateWorker(reopened, nativeGraph: true, replacement: true);
        var error = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => resumed.ResumeDeclarativeAsync(
            applicationId, new(fingerprint), root.Actor, default));
        Assert.AreEqual("bootstrap_execution_reconciliation_required", error.Message);
        Assert.AreEqual(1, root.Writes);
        Assert.IsNull((await ReadExecutionAsync(resumed, applicationId, root.Actor)).Steps[1].Receipt);
        Assert.IsFalse(await resumed.ProcessNextAsync(default));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ReplacementConfirmsItsPublishedVersionAfterRestartBeforeUnlist(bool changeDraftAfterReconciliation)
    {
        const string version = "2.0.0";
        using var root = new TestDatabase();
        string applicationId;
        string fingerprint;
        ResourceLifecycleTarget predecessor;
        StoredResource<SchemaVersionResource> publication;
        await using (var host = root.Open())
        {
            (predecessor, _) = await SeedAsync(host);
            var worker = root.CreateWorker(host, nativeGraph: true, replacement: true, losePublicationReceipt: true);
            var selection = await root.ReplacementAsync(predecessor, successorPublicationVersion: version);
            var preview = await worker.PreviewAsync(selection, root.Actor, default);
            var plan = preview.DeclarativePlan!;
            Assert.IsTrue(plan.CanApprove);
            Assert.HasCount(3, plan.Actions);
            Assert.AreEqual(version, plan.Actions[1].SchemaPublication?.Version);
            Assert.AreEqual(plan.Actions[0].Id, plan.Actions[1].SchemaPublication?.DraftActionId);
            Assert.AreEqual(plan.Actions[1].Id, plan.Actions[2].Unlist?.SuccessorPublicationActionId);

            fingerprint = plan.Fingerprint;
            applicationId = (await worker.StartAsync(ReplacementRequest(selection, fingerprint), root.Actor, default)).Name;
            Assert.IsTrue(await worker.ProcessNextAsync(default));
            Assert.IsTrue(await worker.ProcessNextAsync(default));
            var interrupted = await ReadExecutionAsync(worker, applicationId, root.Actor);
            Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, interrupted.Steps[1].State);
            Assert.IsNull(interrupted.Steps[1].Receipt);
            Assert.AreEqual(BootstrapDeclarativeStepState.Pending, interrupted.Steps[2].State);
            Assert.IsTrue(await IsListedAsync(host, predecessor));

            publication = (await ReadSuccessorVersionAsync(host, version))!;
            Assert.IsNotNull(publication);
            Assert.AreEqual(interrupted.ApplicationId, publication.Value.Governance.AppliedBy?.ApplicationId);
            Assert.AreEqual(interrupted.Steps[0].Receipt?.Revision?.Uid, publication.Value.SchemaUid);
        }

        await using var reopened = root.Open();
        var resumed = root.CreateWorker(reopened, nativeGraph: true, replacement: true);
        Assert.IsNotNull(await resumed.ResumeDeclarativeAsync(applicationId, new(fingerprint), root.Actor, default));
        Assert.IsTrue(await resumed.ProcessNextAsync(default));
        var reconciled = await ReadExecutionAsync(resumed, applicationId, root.Actor);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, reconciled.Steps[1].State);
        Assert.AreEqual(publication.Value.Uid, reconciled.Steps[1].Receipt?.Revision?.Uid);
        Assert.AreEqual(publication.ETag, reconciled.Steps[1].Receipt?.Revision?.ETag);
        Assert.AreEqual(version, reconciled.Steps[1].Receipt?.Revision?.Version);
        Assert.AreEqual(BootstrapDeclarativeStepState.Pending, reconciled.Steps[2].State);
        Assert.IsTrue(await IsListedAsync(reopened, predecessor));

        if (changeDraftAfterReconciliation)
            await ChangeSchemaAsync(reopened, Successor);
        Assert.IsTrue(await resumed.ProcessNextAsync(default));
        Assert.IsFalse(await resumed.ProcessNextAsync(default));
        var completed = await ReadExecutionAsync(resumed, applicationId, root.Actor);
        Assert.AreEqual(changeDraftAfterReconciliation ? BootstrapDeclarativeStepState.AwaitingApproval
            : BootstrapDeclarativeStepState.Committed, completed.Steps[2].State);
        Assert.AreEqual(changeDraftAfterReconciliation, await IsListedAsync(reopened, predecessor));
        Assert.AreEqual(publication.ETag, (await ReadSuccessorVersionAsync(reopened, version))?.ETag);
        Assert.AreEqual(1, root.SchemaCreates);
        Assert.AreEqual(1, root.SchemaPublications);
    }

    [TestMethod]
    public async Task ReplacementCannotAdoptAPublicationWrittenOutsideTheApprovedApplication()
    {
        const string version = "2.0.0";
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (predecessor, _) = await SeedAsync(host);
        var worker = root.CreateWorker(host, nativeGraph: true, replacement: true);
        var selection = await root.ReplacementAsync(predecessor, successorPublicationVersion: version);
        var preview = await worker.PreviewAsync(selection, root.Actor, default);
        var application = await worker.StartAsync(ReplacementRequest(selection, preview.Digest), root.Actor, default);
        Assert.IsTrue(await worker.ProcessNextAsync(default));
        var draft = (await ReadSuccessorAsync(host))!.Value;
        StoredResource<SchemaVersionResource> foreign;
        using (host.GetRequiredService<Agentstration.Identity.CurrentRequestContext>().PushSystem())
        {
            foreign = await host.GetRequiredService<IResourceStore>().CreateImmutableAsync(new SchemaVersionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SchemaResourceKinds.SchemaVersion,
                ScopeRef = Successor.ScopeRef,
                Metadata = new() { Name = SchemaManagementService.VersionResourceName(draft.Name, version), Namespace = draft.Namespace },
                Generation = 1,
                SchemaUid = draft.Uid,
                SchemaName = draft.Name,
                SchemaNamespace = draft.Namespace,
                SchemaGeneration = draft.Generation,
                Version = version,
                Format = draft.Definition.Format,
                Dialect = draft.Definition.Dialect,
                Content = draft.Definition.Content,
                DefinitionHash = SchemaManagementService.DefinitionHash(draft),
                PublishedAt = root.Clock.GetUtcNow()
            }, default);
        }

        Assert.IsTrue(await worker.ProcessNextAsync(default));
        var blocked = await ReadExecutionAsync(worker, application.Name, root.Actor);
        Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, blocked.Steps[1].State);
        Assert.AreEqual("bootstrap_replacement_publication_exists", blocked.Steps[1].Code);
        Assert.AreEqual(BootstrapDeclarativeStepState.Pending, blocked.Steps[2].State);
        Assert.IsTrue(await IsListedAsync(host, predecessor));
        Assert.AreEqual(foreign.Value.Uid, (await ReadSuccessorVersionAsync(host, version))?.Value.Uid);
        Assert.AreEqual(0, root.SchemaPublications);
    }

    private static async Task<StoredResource<SchemaVersionResource>?> ReadSuccessorVersionAsync(IServiceProvider host, string version)
    {
        using var system = host.GetRequiredService<Agentstration.Identity.CurrentRequestContext>().PushSystem();
        return await host.GetRequiredService<IResourceStore>().GetExactAsync<SchemaVersionResource>(new(Successor.ScopeRef,
            Successor.Namespace, SchemaResourceKinds.SchemaVersion, SchemaManagementService.VersionResourceName(Successor.Name, version)), default);
    }

    private static ApplyBootstrapProfilesRequest ReplacementRequest(BootstrapProfileSelection selection, string fingerprint) =>
        new([], fingerprint, RequestId: Guid.NewGuid()) { Composition = selection.Composition, DeclarativePlanOptions = selection.DeclarativePlanOptions };

    private static async Task<BootstrapDeclarativeExecution> ReadExecutionAsync(BootstrapProfileManagementService worker, string name, Guid actor) =>
        (await worker.GetApplicationAsync(name, actor, default))!.Definition.DeclarativeExecution!;

    private static async Task<bool> IsListedAsync(IServiceProvider host, ResourceLifecycleTarget target) =>
        (await host.GetRequiredService<IResourceLifecycleStore>().GetAsync(target, default))?.State.IsListed != false;

    private static async Task<StoredResource<SchemaResource>?> ReadSuccessorAsync(IServiceProvider host)
    {
        using var system = host.GetRequiredService<Agentstration.Identity.CurrentRequestContext>().PushSystem();
        return await host.GetRequiredService<IResourceStore>().GetExactAsync<SchemaResource>(Successor, default);
    }

    private static async Task ChangeSchemaAsync(IServiceProvider host, ScopedResourceAddress address)
    {
        using var system = host.GetRequiredService<Agentstration.Identity.CurrentRequestContext>().PushSystem();
        var store = host.GetRequiredService<IResourceStore>();
        var resource = (await store.GetExactAsync<SchemaResource>(address, default))!;
        await store.PutExactAsync(address.ScopeRef, resource.Value with
        {
            Generation = resource.Value.Generation + 1,
            Definition = resource.Value.Definition with { DisplayName = "Changed after approval" }
        }, resource.ETag, false, default);
    }

    private sealed partial class TestDatabase
    {
        private const string SuccessorProfile = "replacement";
        public int SchemaCreates { get; private set; }
        public int SchemaPublications { get; private set; }
        private string ProfileRoot => Path.Combine(root.FullName, "profiles");
        public string SuccessorPath => Path.Combine(ProfileRoot, SuccessorProfile, "schema.yaml");

        public async Task<BootstrapProfileSelection> ReplacementAsync(ResourceLifecycleTarget predecessor, bool publish = false,
            string? successorPublicationVersion = null, string schemaType = "object")
        {
            var profileDirectory = Directory.CreateDirectory(Path.Combine(ProfileRoot, SuccessorProfile));
            await File.WriteAllTextAsync(Path.Combine(profileDirectory.FullName, "profile.yaml"), """
                apiVersion: agentstration.io/v1
                kind: BootstrapProfile
                metadata: { name: replacement }
                definition: { version: 1.0.0, targetScope: instance }
                """);
            await File.WriteAllTextAsync(SuccessorPath, $$"""
                apiVersion: agentstration.io/v1
                kind: Schema
                metadata: { name: successor }
                definition: { displayName: Replacement, format: json-schema, content: { type: {{schemaType}} }{{(publish ? ", publishVersion: 1.0.0" : "")}} }

                """);
            var (catalog, _) = CreateCatalogue();
            var profile = (await catalog.LoadAsync([SuccessorProfile], default)).Single().Summary;
            return new([])
            {
                Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Instance,
                    [new(profile.Version, profile.Digest, LocalProfile: profile.Name)], []),
                DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, successorPublicationVersion is null ? 2 : 3)
                { Replace = new(predecessor) { SuccessorPublicationVersion = successorPublicationVersion } }
            };
        }

        private (BootstrapProfileCatalog Catalog, IConfiguration Configuration) CreateCatalogue()
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Agentstration:Bootstrap:Path"] = ProfileRoot }).Build();
            var environment = new Mock<IHostEnvironment>();
            environment.SetupGet(host => host.ContentRootPath).Returns(root.FullName);
            return (new(configuration, environment.Object), configuration);
        }

        private (BootstrapProfileCatalog Catalog, DeclarativeBootstrapService Bootstrap, SchemaManagementService Schema)
            CreateReplacementBootstrap(IServiceProvider host,
            IResourceScopeOperations operations, ISecurityAuditWriter audit, IResourceAccessPolicyService access)
        {
            var (catalog, configuration) = CreateCatalogue();
            var store = host.GetRequiredService<IResourceStore>();
            var scopes = host.GetRequiredService<IResourceScopeResolver>();
            var useAuthority = new DescendantResourceUseAuthorizer(scopes);
            var resolver = new BootstrapExistingDependencyResolver(store, access, useAuthority,
                Mock.Of<IResourceManifestBindingReferenceResolver>(MockBehavior.Strict), host.GetRequiredService<IAgentResourceQueries>());
            var loader = new BootstrapCompositionLoader(catalog,
                (_, _, _) => throw new InvalidOperationException("The replacement fixture selects a Local profile."),
                (_, _, _) => throw new InvalidOperationException("The replacement fixture selects no catalogue unit."),
                new(new ResourceManifestCatalogReader()), dependencies: new(scopes, resolver));
            var schema = new SchemaManagementService(store, operations, useAuthority,
                new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]), audit, Clock);
            return (catalog, new(configuration, catalog, [new SchemaBootstrapResourceHandler(schema)], NullLogger<DeclarativeBootstrapService>.Instance,
                governance: host.GetRequiredService<IResourceGovernanceContext>(), compositions: loader), schema);
        }
    }
}
