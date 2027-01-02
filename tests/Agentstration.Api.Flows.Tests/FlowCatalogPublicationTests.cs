using System.Text;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.PostgreSql;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Api;
using Agentstration.Infrastructure.Declarative;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Sources.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PgFlowDb = Agentstration.Flows.Storage.PostgreSql.FlowDbContext;
using SqliteFlowDb = Agentstration.Flows.Storage.Sqlite.FlowDbContext;

namespace Agentstration.Application.Tests;

[TestClass]
public sealed class FlowCatalogPublicationTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Local Flow catalogue receipt on SQLite")]
    [DataRow(true, DisplayName = "Local Flow catalogue receipt on PostgreSQL")]
    public async Task LocalFlowPublicationPersistsAndVerifiesExactNativeRevisionAsync(bool postgres)
    {
        var root = Directory.CreateTempSubdirectory("agentstration-flow-catalog-");
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "flows.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            await ExerciseAsync(root, connection, postgres, TestContext.CancellationToken);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static async Task ExerciseAsync(DirectoryInfo root, string connection, bool postgres, CancellationToken token)
    {
        const string authoredNote = "Flow fixture authoring text";
        const string nativeVersion = "5.0.0";
        var id = new FlowId("selected-flow", new("fixtures"));
        var blocked = new FlowId("blocked-flow", id.Namespace);
        var directory = root.CreateSubdirectory("catalog");
        var spec = new DirectFlowDefinition(new(FlowTargetKind.Agent, "assistant", "1"));

        async Task<ResourceManifestCatalogEntry> WriteUnitAsync(FlowId flow)
        {
            var manifest = new DeclarativeResourceEnvelope<DeclarativeFlowDefinition>
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = FlowResourceKinds.Flow,
                Metadata = new() { Name = flow.Value, Namespace = flow.Namespace, Tags = new Dictionary<string, string> { ["team"] = "catalogue" } },
                Definition = new() { Version = nativeVersion, Spec = spec, Description = authoredNote, Activate = false }
            };
            var bytes = Encoding.UTF8.GetBytes(ResourceManifestSerializer.ToJson(manifest));
            using var json = JsonDocument.Parse(bytes);
            var path = $"{flow.Value}.json";
            await File.WriteAllBytesAsync(Path.Combine(directory.FullName, path), bytes, token);
            return new()
            {
                Identity = new(FlowResourceKinds.Flow, flow.Namespace, flow.Value, "2.0.0", "fr-FR"),
                Path = path,
                ContentDigest = ResourceManifestCatalogReader.Digest(bytes),
                CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(json.RootElement)
            };
        }

        var entry = await WriteUnitAsync(id);
        var conflictEntry = await WriteUnitAsync(blocked);
        await File.WriteAllBytesAsync(Path.Combine(directory.FullName, "catalog.yaml"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            apiVersion = ResourceApiVersions.CoreV1,
            kind = ResourceManifestCatalogContract.Kind,
            metadata = new { name = "flow-catalog" },
            definition = new { entries = new[] { entry, conflictEntry } }
        }, JsonSerializerOptions.Web), token);
        var catalog = new LocalResourceManifestCatalog(new([new FlowCatalogManifestDefinitionValidator()]), directory.FullName, "catalog.yaml");
        var pin = (await catalog.BrowseAsync(token)).Pin;
        var actorA = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var actorB = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var scopeA = ResourceScopeRef.Workspace(actorA.WorkspaceId);
        var scopeB = ResourceScopeRef.Workspace(actorB.WorkspaceId);
        var authorization = new FixtureAuthorization(actorA.PrincipalId, actorB.PrincipalId);
        FlowCatalogPublicationReceipt first;
        FlowCatalogPublicationReceipt second;
        await using (var host = CreateHost(root, connection, postgres, authorization))
        {
            await InitializeAsync(host, postgres, token);
            var installation = host.GetRequiredService<InstallationMetadata>();
            await installation.InitializeAsync(token);
            var installed = await installation.ReadAsync(token);
            LocalResourceCatalogSelector Select(ResourceManifestCatalogEntry unit) =>
                new(new(pin.Identity, unit.Identity), installed, pin.IndexDigest, unit.ContentDigest, unit.CanonicalDigest);
            var selector = Select(entry);
            var identity = host.GetRequiredService<IIdentityStore>();
            await SeedAsync(identity, actorA, true, token);
            await SeedAsync(identity, actorB, false, token);
            var context = host.GetRequiredService<CurrentRequestContext>();
            var resources = host.GetRequiredService<IResourceStore>();
            var agentA = await SeedAgentAsync(resources, context, scopeA, id.Namespace, token);
            var agentB = await SeedAgentAsync(resources, context, scopeB, id.Namespace, token);
            var repository = host.GetRequiredService<IFlowRepository>();
            var provisioning = Provisioning(host, catalog, repository);

            using (context.Push(actorB))
                await Assert.ThrowsExactlyAsync<AuthorizationDeniedException>(() => provisioning.MaterializeAsync(selector, scopeB, token));
            Assert.IsNull(await repository.GetExactAsync(scopeB, id, token));
            await identity.AddPlatformAdministratorAsync(new(actorB.PrincipalId, DateTimeOffset.UnixEpoch), token);

            using (context.Push(actorA))
            {
                var missingTarget = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => provisioning.MaterializeAsync(selector, scopeA, token));
                Assert.AreEqual("flow_catalog_target_unresolved", missingTarget.Code);
                Assert.IsNull(await repository.GetExactAsync(scopeA, id, token));
                Assert.IsNull(await host.GetRequiredService<IAgentResourceQueries>().FindRevisionAsync(agentA.Uid, 1, token));
            }
            var targetA = await PublishAgentAsync(resources, context, agentA, token);
            _ = await PublishAgentAsync(resources, context, agentB, token);

            var orphan = await repository.CreateVersionAsync(new(scopeA, blocked, nativeVersion, null, spec,
                new Dictionary<string, string>(), DateTimeOffset.UnixEpoch), token);
            using (context.Push(actorA))
            {
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => provisioning.MaterializeAsync(selector, scopeB, token));
                await Assert.ThrowsExactlyAsync<FlowConcurrencyException>(() => provisioning.MaterializeAsync(Select(conflictEntry), scopeA, token));
                Assert.IsNull(await repository.GetExactAsync(scopeA, blocked, token));
                Assert.IsNull(await repository.FindCatalogPublicationAsync(scopeA, blocked, nativeVersion, token));
                Assert.AreEqual(orphan.ETag, (await repository.GetVersionExactAsync(scopeA, blocked, nativeVersion, token))?.ETag);

                var attempts = await Task.WhenAll(provisioning.MaterializeAsync(selector, scopeA, token),
                    provisioning.MaterializeAsync(selector, scopeA, token));
                first = attempts[0].Receipt;
                Assert.AreEqual(1, attempts.Count(result => result.Created));
                Assert.AreEqual(first, attempts[1].Receipt);
                Assert.AreEqual(entry.Identity.Version, first.Evidence.Reference.Manifest.Version);
                Assert.AreEqual(nativeVersion, first.PublishedVersion);
                var live = await repository.GetExactAsync(scopeA, id, token);
                Assert.IsNotNull(live);
                Assert.IsNull(live.Value.ActiveVersion);
                Assert.IsFalse(string.IsNullOrWhiteSpace(live.Value.MetadataETag));
                Assert.AreEqual("catalogue", live.Value.ResourceMetadata.Tags["team"]);
                Assert.AreEqual(ResourceGovernance.User, live.Value.Governance);
                var publication = (await repository.ListVersionsExactAsync(scopeA, id, token)).Single();
                Assert.AreEqual(live.Value.Uid, first.ResourceUid);
                Assert.AreEqual(publication.Value.ResourceUid, first.ResourceUid);
                Assert.AreEqual(publication.ETag, first.PublicationETag);
                Assert.AreEqual(publication.Value.DefinitionHash, first.DefinitionHash);
                Assert.AreEqual(authoredNote, publication.Value.Description);
                Assert.AreNotEqual(first.Evidence.CanonicalDigest, first.DefinitionHash);
                var target = ((DirectFlowDefinition)publication.Value.Definition).Target;
                Assert.AreEqual(scopeA, target.ScopeRef);
                Assert.AreEqual(targetA.Uid, target.RevisionUid);
                await repository.UpdateAsync(live.Value with { Version = "6.0.0", Description = "Later authoring edit" }, live.ETag, token);
                Assert.IsNull(await repository.GetVersionExactAsync(scopeA, id, "6.0.0", token));
                Assert.AreEqual(first, (await provisioning.MaterializeAsync(selector, scopeA, token)).Receipt);
            }
            using (context.Push(actorB))
            {
                second = (await provisioning.MaterializeAsync(selector, scopeB, token)).Receipt;
                Assert.AreEqual(first.Evidence, second.Evidence);
                Assert.AreNotEqual(first.ResourceUid, second.ResourceUid);
                await Assert.ThrowsExactlyAsync<ResourceScopeAccessDeniedException>(() => provisioning.VerifyNativeReferenceAsync(first, token));
            }
            var payloads = await ReceiptPayloadsAsync(host, postgres, token);
            Assert.HasCount(2, payloads);
            foreach (var payload in payloads)
            {
                Assert.DoesNotContain(authoredNote, payload);
                Assert.DoesNotContain(directory.FullName, payload);
                Assert.DoesNotContain("selected-flow.json", payload);
                Assert.DoesNotContain("\"definition\"", payload);
            }
        }

        File.Delete(Path.Combine(directory.FullName, entry.Path));
        await using var restarted = CreateHost(root, connection, postgres, authorization);
        var reopened = restarted.GetRequiredService<IFlowRepository>();
        var verify = Provisioning(restarted, catalog, reopened);
        var restartedContext = restarted.GetRequiredService<CurrentRequestContext>();
        using (restartedContext.Push(actorA))
        {
            Assert.AreEqual(first, await verify.VerifyNativeReferenceAsync(first, token));
            var wrongHash = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
                verify.VerifyNativeReferenceAsync(first with { DefinitionHash = "different" }, token));
            Assert.AreEqual("flow_catalog_publication_stale", wrongHash.Code);
            var retained = await reopened.GetExactAsync(scopeA, id, token);
            Assert.IsNotNull(retained);
            await reopened.DeleteExactAsync(scopeA, id, retained.ETag, token);
            var replacement = await reopened.CreateAsync(retained.Value with { Uid = Guid.NewGuid() }, token);
            _ = await reopened.CreateVersionAsync(new(scopeA, id, nativeVersion, null, spec, new Dictionary<string, string>(),
                DateTimeOffset.UnixEpoch, DefinitionHash: first.DefinitionHash)
            { ResourceUid = replacement.Value.Uid }, token);
            var stale = await Assert.ThrowsExactlyAsync<FlowValidationException>(() => verify.VerifyNativeReferenceAsync(first, token));
            Assert.AreEqual("flow_catalog_publication_stale", stale.Code);
            Assert.AreEqual(first, await reopened.FindCatalogPublicationAsync(scopeA, id, nativeVersion, token));
        }
        using (restartedContext.Push(actorB))
            Assert.AreEqual(second, await verify.VerifyNativeReferenceAsync(second, token));
    }

    private static ServiceProvider CreateHost(DirectoryInfo root, string connection, bool postgres, IAuthorizationService authorization)
    {
        var services = new ServiceCollection()
            .AddSingleton(TimeProvider.System)
            .AddSingleton<CurrentRequestContext>()
            .AddSingleton<ICurrentRequestContext>(provider => provider.GetRequiredService<CurrentRequestContext>())
            .AddSingleton<IRequestContextScopeFactory>(provider => provider.GetRequiredService<CurrentRequestContext>())
            .AddSingleton(authorization)
            .AddSingleton<IPlatformAuthorizationService, PlatformAuthorizationService>()
            .AddSingleton<IResourceScopeOperations, ResourceScopeOperationService>()
            .AddSingleton<IResourceIdentityContributor, FlowResourceIdentityContributor>()
            .AddSingleton<IResourceIdentityCatalog, ResourceIdentityCatalog>()
            .AddSingleton<InstallationMetadata>();
        services.AddSqliteResourceManagement($"Data Source={Path.Combine(root.FullName, "control-plane.db")};Pooling=False");
        if (postgres) services.AddPostgreSqlFlowStorage(connection);
        else services.AddSqliteFlowStorage(connection);
        return services.BuildServiceProvider();
    }

    private static LocalFlowProvisioning Provisioning(ServiceProvider host, IResourceManifestCatalog catalog, IFlowRepository repository)
    {
        var governance = host.GetRequiredService<IResourceGovernanceContext>();
        var resources = host.GetRequiredService<IResourceStore>();
        var context = host.GetRequiredService<CurrentRequestContext>();
        var references = new FlowAgentReferenceResolver(new ResourceReferenceResolver(resources, host.GetRequiredService<IResourceScopeResolver>()),
            null!, null!, host.GetRequiredService<IAgentResourceQueries>(), context, null!);
        var flows = new FlowService(repository, TimeProvider.System, [], new FixtureSchemaResolver(),
            agentReferences: references, governanceContext: governance);
        return new(new(catalog, host.GetRequiredService<InstallationMetadata>(), context,
            host.GetRequiredService<IPlatformAuthorizationService>()), flows, host.GetRequiredService<IResourceScopeOperations>(),
            host.GetRequiredService<IResourceIdentityCatalog>(), governance, new FixtureVersion());
    }

    private static async Task InitializeAsync(ServiceProvider host, bool postgres, CancellationToken token)
    {
        await host.GetRequiredService<IResourceStore>().InitializeAsync(token);
        if (postgres)
        {
            await using var context = await host.GetRequiredService<IDbContextFactory<PgFlowDb>>().CreateDbContextAsync(token);
            Assert.IsFalse(context.Database.HasPendingModelChanges());
            await context.Database.MigrateAsync(token);
        }
        await host.GetRequiredService<IFlowRepository>().InitializeAsync(token);
    }

    private static async Task<List<string>> ReceiptPayloadsAsync(ServiceProvider host, bool postgres, CancellationToken token)
    {
        await using DbContext context = postgres
            ? await host.GetRequiredService<IDbContextFactory<PgFlowDb>>().CreateDbContextAsync(token)
            : await host.GetRequiredService<IDbContextFactory<SqliteFlowDb>>().CreateDbContextAsync(token);
        return postgres
            ? await context.Database.SqlQueryRaw<string>("""SELECT "Payload" AS "Value" FROM flow."FlowResources" WHERE "Kind" = 'catalogPublicationReceipt'""").ToListAsync(token)
            : await context.Database.SqlQueryRaw<string>("""SELECT "Payload" AS "Value" FROM "FlowResources" WHERE "Kind" = 'catalogPublicationReceipt'""").ToListAsync(token);
    }

    private static async Task SeedAsync(IIdentityStore identity, RequestContext actor, bool administrator, CancellationToken token)
    {
        var now = DateTimeOffset.UnixEpoch;
        await identity.AddTenantAsync(new(actor.TenantId, $"t-{actor.TenantId:N}", "Tenant", TenantStatus.Active, now), token);
        await identity.AddWorkspaceAsync(new(actor.WorkspaceId, actor.TenantId, $"w-{actor.WorkspaceId:N}", "Workspace", WorkspaceStatus.Active, now), token);
        await identity.AddPrincipalAsync(new(actor.PrincipalId, PrincipalKind.Human, "Operator", null, PrincipalStatus.Active, now), token);
        if (administrator) await identity.AddPlatformAdministratorAsync(new(actor.PrincipalId, now), token);
    }

    private static async Task<AgentResource> SeedAgentAsync(IResourceStore store, CurrentRequestContext context, ResourceScopeRef owner,
        ResourceNamespace resourceNamespace, CancellationToken token)
    {
        using var system = context.PushSystem();
        var stored = await store.PutExactAsync(owner, new AgentResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.Agent,
            Metadata = new() { Name = "assistant", Namespace = resourceNamespace },
            ScopeRef = owner,
            Generation = 1,
            Definition = new() { DisplayName = "Assistant", Instructions = "Fixture Agent", ModelProfile = new("fixture-model") }
        }, null, true, token);
        return stored.Value;
    }

    private static async Task<AgentRevision> PublishAgentAsync(IResourceStore store, CurrentRequestContext context, AgentResource agent,
        CancellationToken token)
    {
        using var system = context.PushSystem();
        var hash = new string('a', 64);
        var stored = await store.CreateImmutableAsync(new AgentRevision
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = AgentResourceKinds.AgentRevision,
            Metadata = new() { Name = AgentRevision.NameFor(agent.Name, agent.Generation, agent.Uid), Namespace = agent.Namespace },
            ScopeRef = agent.ScopeRef,
            Generation = 1,
            AgentNamespace = agent.Namespace,
            AgentName = agent.Name,
            AgentUid = agent.Uid,
            AgentVersion = agent.Generation,
            CreatedAt = DateTimeOffset.UnixEpoch,
            DefinitionHash = hash,
            ProvisioningState = ProvisioningState.Succeeded,
            Definition = new()
            {
                AgentId = agent.Uid,
                AgentKey = agent.Name,
                DisplayName = agent.Definition.DisplayName,
                Description = string.Empty,
                AgentVersion = agent.Generation,
                EffectiveInstructions = agent.Definition.Instructions,
                ModelProfileName = agent.Definition.ModelProfile.Name,
                RuntimeProfileName = agent.Definition.RuntimeProfile.Name,
                EffectiveToolNames = [],
                MiddlewareIds = [],
                ContextProviderIds = [],
                Capabilities = [],
                Handler = agent.Definition.Handler,
                DefinitionHash = hash
            }
        }, token);
        return stored.Value;
    }

    private sealed class FixtureAuthorization(Guid first, Guid second) : IAuthorizationService
    {
        private static readonly IReadOnlySet<string> Permissions = new HashSet<string>(StringComparer.Ordinal)
        { AuthorizationPermissions.ResourcesWrite, AuthorizationPermissions.ResourcesRead };

        public Task<IReadOnlySet<string>> GetPermissionsAsync(RequestContext context, CancellationToken cancellationToken) =>
            Task.FromResult(context.PrincipalId == first || context.PrincipalId == second ? Permissions : new HashSet<string>());

        public async Task<bool> HasPermissionAsync(RequestContext context, string permission, CancellationToken cancellationToken) =>
            (await GetPermissionsAsync(context, cancellationToken)).Contains(permission);

        public async Task EnsurePermissionAsync(RequestContext context, string permission, CancellationToken cancellationToken)
        {
            if (!await HasPermissionAsync(context, permission, cancellationToken)) throw new AuthorizationDeniedException(permission);
        }
    }

    private sealed class FixtureSchemaResolver : ISchemaBindingResolver
    {
        public ValueTask<SchemaBindingSnapshot> ResolveAsync(string path, SchemaBinding binding,
            SchemaBindingResolutionContext context, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The direct Flow fixture does not resolve schemas.");
    }

    private sealed class FixtureVersion : IAgentstrationVersionProvider
    {
        public string CurrentVersion => "1.2.3";
    }

    public TestContext TestContext { get; set; } = null!;
}
