using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Packs;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private const string NantesArchiveDigest = "sha256:eb0ddb866543d3ba43b2e51ed641973a198e297c4d52f291c2d0518e38a681ed";
    private const string NantesArchiveName = "nantes-1.0.1.pack.zip";

    [TestMethod]
    [DataRow(false, DisplayName = "Canonical Nantes archive selection and checkpoint on SQLite")]
    [DataRow(true, DisplayName = "Canonical Nantes archive selection and checkpoint on PostgreSQL")]
    public async Task CanonicalNantesArchiveSelectsScopedVariantsAndResumesTheMarker(bool postgres)
    {
        var path = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_CANONICAL_PACK");
        if (string.IsNullOrEmpty(path)) Assert.Inconclusive("Set AGENTSTRATION_TEST_NANTES_CANONICAL_PACK to the frozen Nantes archive.");
        var token = TestContext.CancellationToken;
        var root = Directory.CreateTempSubdirectory("agentstration-nantes-offline-");
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrEmpty(connection)) Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            await VerifyNantesArchiveAsync(path, connection, postgres, root.FullName, token);
        }
        finally { root.Delete(recursive: true); }
    }

    private async Task VerifyNantesArchiveAsync(string path, string connection, bool postgres, string root, CancellationToken token)
    {
        var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var owner = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var tenant = ResourceScopeRef.Tenant(actor.TenantId);
        var destination = new BootstrapApplicationTarget(actor.TenantId, actor.WorkspaceId);
        var applicationId = Guid.NewGuid();
        var clock = new TestClock();
        var identity = new PackIdentity("agentstration", "nantes");
        var address = new ScopedResourceAddress(owner, identity.Namespace, SchemaResourceKinds.Schema, "nantes-qualification-marker");
        var applicationAddress = new ScopedResourceAddress(owner, ResourceNamespace.Default, BootstrapKinds.BootstrapApplication,
            applicationId.ToString("N"));
        BootstrapPackProfilePin markerPin;
        Guid schemaUid;
        string schemaEtag;
        await using (var host = CreateHost(connection, postgres, actor, actor, clock))
        {
            if (postgres)
            {
                await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync(token);
                await db.Database.MigrateAsync(token);
            }
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            await SeedWorkspaceAsync(host.GetRequiredService<IIdentityStore>(), actor, token);
            using var caller = host.GetRequiredService<CurrentRequestContext>().Push(actor);
            var (imports, reader, loader) = NantesCatalogue(host, root, clock);
            await using var stream = File.OpenRead(path);
            var preview = await imports.PreviewArchiveAsync(stream, NantesArchiveName, token);
            Assert.AreEqual(NantesArchiveDigest, preview.Proof.Archive.ArchiveDigest);
            Assert.AreEqual(identity, preview.Proof.Archive.Identity);
            Assert.AreEqual(PackImportValidation.Ready, preview.Validation);
            Assert.IsEmpty(await store.ListExactAsync<SchemaResource>(owner, address.Kind, 0, 100, token));
            stream.Position = 0;
            await imports.ImportArchiveAsync(stream, NantesArchiveName, NantesArchiveDigest, token);
            var retained = (await imports.ListRetainedVersionsAsync(identity, 10, null, token)).Items.Single();
            Assert.IsNotNull(retained.ImportCatalogueUid);
            var nantes = Select(retained, "nantes");
            var marker = Select(retained, "qualification-marker");
            markerPin = marker.Pack!;
            var built = await SeedNantesBuildAsync(store, new FileSystemPackArtifactStore(Path.Combine(root, "archives")), path, owner, nantes, clock, token);
            await using var existing = await loader.LoadAsync(Composition(built), destination, token, variant: "ollama");
            await using var future = await loader.InspectWorkspacePlanAsync(Composition(nantes), tenant, "foundry", token);
            Assert.IsTrue(built.Pack == existing.Composition?.Profiles.Single().Pack);
            Assert.IsNotNull(built.Pack?.Build);
            Assert.IsNotNull(nantes.Pack?.Imported);
            CheckNantesRoots(existing.Profiles.Single(), "ollama", "bootstrap-ollama");
            CheckNantesRoots(future.Profiles.Single(), "foundry", "foundry");
            CheckNantesModelInputs(existing.Profiles.Single(), owner, future.Profiles.Single(), tenant);
            Assert.HasCount(33, future.ProspectiveRoots);
            Assert.IsTrue(future.ProspectiveRoots.All(item => item.Publication.Pack == nantes.Pack));
            Assert.IsNull(await host.GetRequiredService<PackDeploymentService>().GetAsync(owner, identity, token));
            await CheckNantesBorrowedDependenciesAsync(host, actor, owner, tenant, existing.Profiles.Single(), future.Profiles.Single(), token);
            TestContext.WriteLine("Exact archive through Workspace Project Build A and retained Instance import B: 33 roots per variant, 31 common, /instance/default/bootstrap-ollama or /instance/default/foundry.");

            await using var marked = await loader.LoadAsync(Composition(marker), destination, token);
            var profile = marked.Profiles.Single();
            var resource = profile.Resources.Single();
            var revision = profile.CompositionRevision!;
            var tracker = host.GetRequiredService<PackDeploymentService>();
            var authority = new BootstrapPackResourceAuthority(reader, tracker);
            var coordinator = new BootstrapPackApplication(tracker, authority);
            var approvals = await coordinator.DescribeAsync([revision], owner, null, [], token);
            var action = new BootstrapDeclarativePlanAction("create-marker", BootstrapDeclarativeActionKind.Create, address.Address, owner,
                marked.Composition!.Roots.Single(), null, null, [], ["selected"])
            { ExpectedPack = markerPin };
            var plan = BootstrapDeclarativePlanBuilder.Build(actor.PrincipalId, new(BootstrapDeclarativeSelectionMode.Explicit, 1),
                new(BootstrapProfileScope.Workspace, owner, null), null, [revision], [action], [], token, packDeployments: approvals);
            var execution = BootstrapDeclarativeJournal.Approve(applicationId, plan, plan.Fingerprint, actor.PrincipalId);
            execution = BootstrapDeclarativeJournal.Claim(execution, "nantes-offline", clock.GetUtcNow(), TimeSpan.FromMinutes(2));
            execution = BootstrapDeclarativeJournal.Begin(execution, execution.Lease!, action.Id, clock.GetUtcNow());
            await coordinator.AdmitAsync(execution, action, owner, token);
            var application = new ResourceBootstrapApplication(profile.Summary.Name, profile.Summary.Name, profile.Summary.Version,
                applicationId, owner, resource.Location);
            var service = new SchemaManagementService(store, host.GetRequiredService<IResourceScopeOperations>(),
                host.GetRequiredService<DescendantResourceUseAuthorizer>(), new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]),
                new FixtureAudit(), clock);
            var handler = new SchemaBootstrapResourceHandler(service);
            var operation = new BootstrapResourceOperationContext(profile.Summary.Name, resource.Location, BootstrapProfileScope.Workspace, destination);
            Assert.AreEqual(BootstrapResourceApplyResult.Created,
                await authority.ReconcileAsync(markerPin, application, address, null, null,
                    (verified, cancellation) => handler.ApplyAsync(verified.Resource, operation, cancellation), token));
            var schema = await store.GetExactAsync<SchemaResource>(address, token);
            Assert.IsNotNull(schema);
            schemaUid = schema.Value.Uid;
            schemaEtag = schema.ETag;
            Assert.AreEqual("object", schema.Value.Definition.Content.GetProperty("type").GetString());
            Assert.IsNotNull(schema.Value.Governance.ManagedBy);
            Assert.IsNull((await tracker.GetAsync(owner, identity, token))?.Value.Definition.Active);

            // Persist the running journal after the native write and before receipt confirmation.
            using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
            await store.PutExactAsync(owner, new BootstrapApplicationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = BootstrapKinds.BootstrapApplication,
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = applicationAddress.Name },
                Definition = new()
                {
                    Scope = BootstrapProfileScope.Workspace,
                    Digest = plan.Fingerprint,
                    Status = BootstrapApplicationStatus.Running,
                    StartedAt = clock.GetUtcNow(),
                    DeclarativeExecution = execution
                }
            }, null, true, token);
        }

        await using var reopened = CreateHost(connection, postgres, actor, actor, clock);
        var context = reopened.GetRequiredService<CurrentRequestContext>();
        var reopenedStore = reopened.GetRequiredService<IResourceStore>();
        var deployments = reopened.GetRequiredService<PackDeploymentService>();
        var (_, reopenedReader, _) = NantesCatalogue(reopened, root, clock);
        var applicationCoordinator = new BootstrapPackApplication(deployments, new(reopenedReader, deployments));
        StoredResource<BootstrapApplicationResource>? saved;
        using (context.PushSystem()) saved = await reopenedStore.GetExactAsync<BootstrapApplicationResource>(applicationAddress, token);
        Assert.IsNotNull(saved);
        var checkpoint = saved.Value.Definition.DeclarativeExecution!;
        var previousFence = checkpoint.Fence;
        clock.Advance();
        clock.Advance();
        clock.Advance();
        checkpoint = BootstrapDeclarativeJournal.Claim(checkpoint, "nantes-offline-restarted", clock.GetUtcNow(), TimeSpan.FromMinutes(2));
        Assert.AreEqual(previousFence + 1, checkpoint.Fence);
        using var request = context.Push(actor);
        var step = checkpoint.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, step.State);
        Assert.AreEqual(1, step.Attempts);
        Assert.IsNull(step.Receipt);
        var recoveredSchema = await reopenedStore.GetExactAsync<SchemaResource>(address, token);
        Assert.IsNotNull(recoveredSchema);
        Assert.AreEqual(schemaUid, recoveredSchema.Value.Uid);
        Assert.AreEqual(schemaEtag, recoveredSchema.ETag);
        var recoveredAction = checkpoint.ApprovedPlan.Actions.Single();
        var recoveredApplication = new ResourceBootstrapApplication("qualification-marker", "qualification-marker", "1.0.0",
            applicationId, owner, "pack/qualification-marker/profiles/qualification-marker/marker.json");
        Assert.IsTrue(markerPin == recoveredAction.ExpectedPack);
        _ = await applicationCoordinator.Authority.ReadVerifiedClaimAsync(markerPin, recoveredApplication, address, token);
        var receipt = new BootstrapDeclarativeEffectReceipt(step.Key, address,
            new(schemaUid, recoveredSchema.Value.Generation, schemaEtag, null));
        await applicationCoordinator.RecordAsync(checkpoint, recoveredAction, receipt, owner, recoveredSchema.Value.Governance, token);
        await applicationCoordinator.RecordAsync(checkpoint, recoveredAction, receipt, owner, recoveredSchema.Value.Governance, token);
        await Assert.ThrowsExactlyAsync<BootstrapApprovedPreflightException>(() => applicationCoordinator.FinishAsync(checkpoint, owner, true, token));
        checkpoint = BootstrapDeclarativeJournal.Commit(checkpoint, checkpoint.Lease!, recoveredAction.Id, receipt, clock.GetUtcNow());
        using (context.PushSystem())
        {
            var confirmed = await reopenedStore.PutExactAsync(owner, saved.Value with
            {
                Definition = saved.Value.Definition with { DeclarativeExecution = checkpoint }
            }, saved.ETag, false, token);
            Assert.AreEqual(receipt, confirmed.Value.Definition.DeclarativeExecution?.Steps.Single().Receipt);
        }
        await applicationCoordinator.FinishAsync(checkpoint, owner, true, token);
        var activated = await deployments.GetAsync(owner, identity, token);
        Assert.IsNotNull(activated);
        Assert.AreEqual(NantesArchiveDigest[7..], activated.Value.Definition.Active?.Release.ArchiveSha256);
        Assert.AreEqual(schemaUid, activated.Value.Definition.Active?.Profiles.Single().ManagedInventory.Single().Native.Uid);
        await applicationCoordinator.FinishAsync(checkpoint, owner, true, token);
        Assert.AreEqual(activated.ETag, (await deployments.GetAsync(owner, identity, token))?.ETag);
        Assert.HasCount(1, await reopenedStore.ListExactAsync<SchemaResource>(owner, address.Kind, 0, 100, token));
        TestContext.WriteLine("Checkpoint after native Schema creation: reopened the archive and journal, confirmed one managed receipt and one Schema UID/ETag, replay left activation unchanged.");
        await ExerciseNantesMarkerRemovalAsync(reopened, root, clock, actor, address, markerPin, recoveredSchema, activated, token);
    }

    private static async Task<BootstrapPinnedProfile> SeedNantesBuildAsync(IResourceStore store, IPackArtifactStore artifacts, string path,
        ResourceScopeRef owner, BootstrapPinnedProfile profile, TimeProvider clock, CancellationToken token)
    {
        var retained = profile.Pack!;
        var archive = retained.Selection.Archive;
        var artifact = await artifacts.SaveAsync(await File.ReadAllBytesAsync(path, token), NantesArchiveName, token);
        Assert.AreEqual(archive.ArchiveDigest, $"sha256:{artifact.Sha256}");
        var project = await store.PutExactAsync(owner, new PackProjectResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = PackAuthoringKinds.PackProject,
            Metadata = new() { Name = Guid.NewGuid().ToString("N") },
            Definition = new()
            {
                Publisher = archive.Identity.Publisher,
                PackName = archive.Identity.Name,
                Version = archive.Version,
                SourceArtifact = artifact,
                CreatedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow()
            }
        }, null, true, token);
        var build = await store.PutExactAsync(owner, new PackProjectBuildResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = owner,
            Kind = PackAuthoringKinds.PackProjectBuild,
            Metadata = new() { Name = Guid.NewGuid().ToString("N") },
            Definition = new()
            {
                ProjectId = project.Value.Uid,
                ProjectRevision = project.Value.Definition.Revision,
                Publisher = archive.Identity.Publisher,
                PackName = archive.Identity.Name,
                Version = archive.Version,
                Artifact = artifact,
                PortableProfile = true,
                CreatedAt = clock.GetUtcNow()
            }
        }, null, true, token);
        return profile with { Pack = retained with { Imported = null, Build = new(owner, project.Value.Uid, build.Value.Uid) } };
    }

    private static void CheckNantesRoots(LoadedBootstrapProfile profile, string variant, string providerName)
    {
        Assert.AreEqual(variant, profile.SelectedVariant?.Name);
        Assert.HasCount(33, profile.Resources);
        Assert.HasCount(31, profile.Resources.Where(item => item.Location.Contains("/common/", StringComparison.Ordinal)));
        Assert.IsTrue(profile.Resources.All(item => item.Resource.Metadata.Namespace == new ResourceNamespace("agentstration.nantes")));
        var models = profile.Resources.Where(item => item.Resource.Kind == "ModelProfile").ToArray();
        Assert.HasCount(2, models);
        foreach (var model in models)
        {
            Assert.IsTrue(model.Location.Contains($"/{variant}/", StringComparison.Ordinal));
            var provider = model.Resource.Definition.GetProperty("provider");
            Assert.AreEqual(providerName, provider.GetProperty("name").GetString());
            Assert.AreEqual("/instance", provider.GetProperty("scopeRef").GetString());
        }
        var storage = profile.Resources.Single(item => item.Resource.Kind == "Storage").Resource.Definition;
        var connection = storage.GetProperty("connectedService").GetProperty("resourceRef");
        Assert.AreEqual("nantes-alertes-postgresql", connection.GetProperty("name").GetString());
        Assert.AreEqual("/instance", connection.GetProperty("scopeRef").GetString());
        Assert.IsFalse(profile.Resources.Any(item => item.Resource.Kind is "Vault" or "Secret" or "ModelProvider"));
    }

    private static void CheckNantesModelInputs(LoadedBootstrapProfile ollama, ResourceScopeRef owner,
        LoadedBootstrapProfile foundry, ResourceScopeRef tenant)
    {
        var configuration = new ConfigurationBuilder().Build();
        var service = new DeclarativeBootstrapService(configuration, new BootstrapProfileCatalog(configuration, null!), [],
            NullLogger<DeclarativeBootstrapService>.Instance);
        var ollamaModels = ollama.Resources.Where(item => item.Resource.Kind == ModelResourceKinds.ModelProfile);
        foreach (var model in ollamaModels)
        {
            var bound = service.BindProspectiveModelInput(model.Resource, ollama.Summary.Name, [], owner);
            Assert.AreEqual("qwen3:1.7b", bound.Document.Definition.GetProperty("model").GetProperty("name").GetString());
            Assert.IsTrue(bound.Input?.Configured);
            Assert.IsNotNull(bound.Digest);
        }
        var foundryInputs = new Dictionary<string, (string Key, string Model)>
        {
            ["nantes-tool-chat"] = ("Agentstration:Bootstrap:Parameters:NantesFoundryChatModel", "fixture-tool-chat"),
            ["nantes-json-classifier"] = ("Agentstration:Bootstrap:Parameters:NantesFoundryClassificationModel", "fixture-json-classifier")
        };
        foreach (var model in foundry.Resources.Where(item => item.Resource.Kind == ModelResourceKinds.ModelProfile))
        {
            var (key, selected) = foundryInputs[model.Resource.Metadata.Name];
            var missing = service.BindProspectiveModelInput(model.Resource, foundry.Summary.Name, [], tenant);
            Assert.IsFalse(missing.Input?.Configured);
            Assert.AreEqual(key, missing.Input?.Configuration);
            Assert.IsNull(missing.Digest);
            BootstrapInputSelection Input(string value) => new(foundry.Summary.Name, key, "literal", JsonSerializer.SerializeToElement(value));
            var bound = service.BindProspectiveModelInput(model.Resource, foundry.Summary.Name, [Input(selected)], tenant);
            var changed = service.BindProspectiveModelInput(model.Resource, foundry.Summary.Name, [Input(selected + "-changed")], tenant);
            Assert.IsTrue(bound.Input?.Configured);
            Assert.AreEqual(selected, bound.Document.Definition.GetProperty("model").GetProperty("name").GetString());
            Assert.IsNotNull(bound.Digest);
            Assert.AreNotEqual(bound.Digest, changed.Digest);
        }
    }

    private async Task<Guid> CheckNantesBorrowedDependenciesAsync(IServiceProvider host, RequestContext actor, ResourceScopeRef owner,
        ResourceScopeRef tenant, LoadedBootstrapProfile ollama, LoadedBootstrapProfile foundry, CancellationToken token,
        string ollamaProviderName = "bootstrap-ollama")
    {
        var instance = ResourceScopeRef.Instance;
        var store = host.GetRequiredService<IResourceStore>();
        var scopes = host.GetRequiredService<IResourceScopeOperations>();
        var resolver = host.GetRequiredService<IResourceScopeResolver>();
        var authorization = host.GetRequiredService<DescendantResourceUseAuthorizer>();
        var contexts = host.GetRequiredService<CurrentRequestContext>();
        var identities = host.GetRequiredService<IResourceIdentityCatalog>();
        var policyStore = host.GetRequiredService<IResourceAccessPolicyStore>();
        var policies = new ResourceAccessPolicyService(identities, policyStore, resolver, scopes, new FixtureAudit());
        var deniedTenant = Guid.NewGuid();
        var vault = new VaultResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = instance,
            Generation = 1,
            Kind = SecretResourceKinds.Vault,
            Metadata = new() { Name = "nantes-alertes-vault" },
            Definition = new() { DisplayName = "Nantes offline Vault", ProviderType = "nantes-offline" }
        };
        var credential = new SecretResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = instance,
            Generation = 1,
            Kind = SecretResourceKinds.Secret,
            Metadata = new() { Name = "nantes-alertes-postgresql-password" },
            Definition = new()
            {
                DisplayName = "Nantes offline credential metadata",
                Key = "fixture-reference",
                Vault = new(vault.Name, instance, ResourceNamespace.Default)
            }
        };
        var database = new ConnectedServiceResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = instance,
            Generation = 1,
            Kind = ConnectedServiceResourceKinds.ConnectedService,
            Metadata = new() { Name = "nantes-alertes-postgresql" },
            Definition = new()
            {
                DisplayName = "Nantes offline PostgreSQL metadata",
                Type = new()
                {
                    Type = new("postgresql", instance, ResourceNamespace.Default),
                    TypeUid = Guid.NewGuid(),
                    Version = "1.1.0",
                    SchemaDigest = "fixture-metadata-only"
                },
                Options = JsonSerializer.SerializeToElement(new { }),
                Bindings = [new() { InputId = "password", Kind = ConnectedServiceBindingKind.Secret, Secret = new(credential.Address, instance) }]
            }
        };
        var providers = new[] { (ollamaProviderName, "ollama"), ("foundry", "microsoft-foundry") };
        var expected = new Dictionary<ResourceAddress, ResourceIdentitySnapshot>();
        using (contexts.PushSystem())
        {
            await host.GetRequiredService<IIdentityStore>().AddTenantAsync(
                new(deniedTenant, $"t-{deniedTenant:N}", "Unrelated tenant", TenantStatus.Active, DateTimeOffset.UnixEpoch), token);
            await SeedAsync(vault);
            await SeedAsync(credential);
            await SeedAsync(database);
            foreach (var (name, adapter) in providers)
                await SeedAsync(new ModelProviderResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    ScopeRef = instance,
                    Generation = 1,
                    Kind = ModelResourceKinds.ModelProvider,
                    Metadata = new() { Name = name },
                    Definition = new()
                    {
                        DisplayName = name,
                        ContributionId = adapter,
                        Extension = new("fixture-model-metadata", instance, ResourceNamespace.Default)
                    }
                });
        }
        var secrets = new SecretManagementService(store, new ResourceReferenceResolver(store, resolver), scopes, contexts,
            contexts, authorization, policies, [new MetadataOnlyVault()]);
        var external = new BootstrapExistingDependencyResolver(store, policies, authorization,
            new NativeManifestBindingReferenceResolver(null!, secrets), host.GetRequiredService<IAgentResourceQueries>());
        await CheckSelectionAsync(ollama, owner, ollamaProviderName);
        using (contexts.PushTenant(actor.PrincipalId, actor.TenantId))
            await CheckSelectionAsync(foundry, tenant, "foundry");
        using (contexts.PushTenant(actor.PrincipalId, deniedTenant))
            Assert.IsNull(await external.ResolveAsync(new(new(ResourceScopeRef.Tenant(deniedTenant), ollama.Resources[0].Resource.Metadata.Namespace,
                "Storage", "rss-2-0-postgresql"), database.Kind, new(new(database.Name, instance, ResourceNamespace.Default)), [instance]), token));
        TestContext.WriteLine("Both authorized destinations resolve the selected Instance ModelProvider and PostgreSQL ConnectedService, plus the bound Secret and its Vault with exact UID/generation/ETag. An unrelated Tenant cannot resolve the database. Protected values were never read.");
        return deniedTenant;

        async Task SeedAsync<T>(T resource) where T : Resource
        {
            var stored = await store.PutExactAsync(instance, resource, null, true, token);
            var native = await identities.GetIdentityByUidAsync(stored.Value.Uid, token);
            Assert.IsNotNull(native);
            expected.Add(resource.Address, native);
            await policyStore.PutAsync(new(new(native.Uid, native.ScopeRef, native.Namespace, native.Kind, native.Generation),
                [new(tenant, [ResourceAccessAction.Use, ResourceAccessAction.Discover], IncludeDescendants: true)]), null, token);
        }

        async Task CheckSelectionAsync(LoadedBootstrapProfile profile, ResourceScopeRef scope, string providerName)
        {
            var model = DeclarativeBootstrapService.ResolveModelProviderBinding(
                profile.Resources.First(item => item.Resource.Kind == ModelResourceKinds.ModelProfile).Resource,
                profile.Summary, [NantesProviderBinding(providerName, profile.Summary.Name)]);
            var storage = profile.Resources.Single(item => item.Resource.Kind == "Storage").Resource;
            var provider = BootstrapCompositionDependencyPlanner.Describe(model)!.Requirements.Single(item => item.TargetKind == "ModelProvider");
            var service = BootstrapCompositionDependencyPlanner.Describe(storage)!.Requirements.Single(item => item.TargetKind == "ConnectedService");
            Assert.AreEqual(providerName, provider.References.Single().Resource.Name);
            await CheckTargetAsync(model, provider.TargetKind, provider.References.Single());
            await CheckTargetAsync(storage, service.TargetKind, service.References.Single());
            await CheckTargetAsync(storage, credential.Kind, new(new(database.Definition.Bindings.Single().Secret!.Address.Name,
                instance, ResourceNamespace.Default)));
            await CheckTargetAsync(storage, vault.Kind, new(credential.Definition.Vault));

            async Task CheckTargetAsync(BootstrapResourceDocument consumer, string kind, ResourceGraphReference reference)
            {
                var target = await external.ResolveAsync(new(new(scope, consumer.Metadata.Namespace, consumer.Kind, consumer.Metadata.Name),
                    kind, reference, [scope, tenant, instance]), token);
                Assert.IsNotNull(target, kind);
                Assert.AreEqual(instance, target.Address.ScopeRef);
                var native = expected[target.Address.Address];
                Assert.AreEqual(native.Uid, target.Evidence.Uid);
                Assert.AreEqual(native.Generation, target.Evidence.Generation);
                Assert.AreEqual(native.ETag, target.Evidence.ETag);
            }
        }
    }

    private static BootstrapBindingSelection NantesProviderBinding(string name, string profile) =>
        new(profile, "model-provider", new(name, ResourceScopeRef.Instance, ResourceNamespace.Default));

    private sealed class MetadataOnlyVault : ISecretVaultProvider
    {
        public string ProviderType => "nantes-offline";
        internal bool AllowFixtureStatus { get; set; }

        public Task<SecretValueStatus> GetStatusAsync(SecretVaultContext context, string key, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!AllowFixtureStatus || context.ScopeRef != ResourceScopeRef.Instance
                || (context.Vault.Name, key) is not ("nantes-alertes-vault", "fixture-reference") and not (NantesHindsightRegistration, "token"))
                throw UnexpectedIo();
            return Task.FromResult(SecretValueStatus.Configured);
        }

        public Task<SecretValue?> GetAsync(SecretVaultContext context, string key, CancellationToken cancellationToken) => throw UnexpectedIo();
        public Task SetAsync(SecretVaultContext context, string key, SecretValue value, CancellationToken cancellationToken) => throw UnexpectedIo();
        public Task DeleteAsync(SecretVaultContext context, string key, CancellationToken cancellationToken) => throw UnexpectedIo();
        private static AssertFailedException UnexpectedIo() => new("This Vault operation is outside the Nantes fixture contract.");
    }

    private static BootstrapVersionedComposition Composition(BootstrapPinnedProfile profile) =>
        new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, [profile], []);

    private static BootstrapPinnedProfile Select(PackAvailableVersion version, string name)
    {
        var profile = version.Profiles.Single(item => item.Identity.Name == name);
        return new(profile.Identity.Version, profile.Digest)
        {
            Pack = new(new(version.Archive, profile.Identity, profile.Path)) { Imported = new(version.ImportCatalogueUid!.Value) }
        };
    }

    private static (PackImportService Imports, BootstrapPackCompositionReader Reader, BootstrapCompositionLoader Loader)
        NantesCatalogue(ServiceProvider host, string root, TimeProvider clock)
    {
        var archive = new ZipPackArchiveReader();
        var packs = new PackProfileCatalog(archive, null!, new PackSourceCatalogHandler());
        var artifacts = new FileSystemPackArtifactStore(Path.Combine(root, "archives"));
        var store = host.GetRequiredService<IResourceStore>();
        var imports = new PackImportService(archive, packs, artifacts, store, host.GetRequiredService<IRequestContextScopeFactory>(), clock);
        var authoring = new PackAuthoringService(store, artifacts, archive, null!, clock);
        var reader = new BootstrapPackCompositionReader(packs, authoring, host.GetRequiredService<IResourceScopeOperations>(),
            host.GetRequiredService<DescendantResourceUseAuthorizer>(), imports: imports);
        var catalogue = new BootstrapProfileCatalog(new ConfigurationBuilder().Build(), null!);
        var loader = new BootstrapCompositionLoader(catalogue,
            (_, _, _) => throw new AssertFailedException("The canonical Nantes test selects no raw Source."),
            (_, _, _) => throw new AssertFailedException("The canonical Nantes test selects no external catalogue units."),
            new(new ResourceManifestCatalogReader([])), loadPack: reader.ReadAsync);
        return (imports, reader, loader);
    }

    private sealed class FixtureAudit : ISecurityAuditWriter
    {
        public Task WriteAsync(SecurityAuditWrite entry, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
