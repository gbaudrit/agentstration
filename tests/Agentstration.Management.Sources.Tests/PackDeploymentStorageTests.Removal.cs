using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.SystemGraph;
using Agentstration.SystemGraph.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    [TestMethod]
    public async Task LegacyUninstallRequiresItsOwnETagAndPreservesAnExactHomonymousDeployment()
    {
        using var root = new UpgradeDirectory();
        var connection = $"Data Source={Path.Combine(root.Path, "removal.db")};Pooling=False";
        var actor = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var owner = ResourceScopeRef.Workspace(actor.WorkspaceId);
        var clock = new TestClock();
        var ct = TestContext.CancellationToken;
        var pack = new PackIdentity("fixture", "shared-name");
        var legacyAddress = new ScopedResourceAddress(owner, ResourceNamespace.Default, PackKinds.InstalledPack, pack.ResourceName);
        var parameterAddress = new ScopedResourceAddress(owner, ResourceNamespace.Default, ParameterResourceKinds.Parameter, "legacy");
        var deploymentAddress = new ScopedResourceAddress(owner, pack.Namespace, SchemaResourceKinds.Schema, "retained");
        StoredResource<PackDeploymentResource> active;
        StoredResource<SchemaResource> schema;
        await using (var host = CreateHost(connection, false, actor, actor, clock))
        {
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(ct);
            await SeedWorkspaceAsync(host.GetRequiredService<IIdentityStore>(), actor, ct);
            var context = host.GetRequiredService<CurrentRequestContext>();
            using var caller = context.Push(actor);
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            var scopes = (ResourceScopeOperationService)host.GetRequiredService<IResourceScopeOperations>();
            var management = new ParameterManagementService(store, scopes, host.GetRequiredService<DescendantResourceUseAuthorizer>(), []);
            var legacy = new PackManagementService(store, [new ParameterPackResourceHandler(management, scopes)], clock, null, scopes, governance);
            var legacyAuthority = ResourceGovernance.Pack($"{owner.Value}/{PackKinds.InstalledPack}/{pack.ResourceName}", pack.ToString(), "1.0.0");
            StoredResource<ParameterResource> parameter;
            using (governance.Push(legacyAuthority))
                parameter = await store.PutExactAsync(owner, Parameter(parameterAddress), null, true, ct);
            var installation = await store.PutExactAsync(owner, new InstalledPackResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = owner,
                Kind = PackKinds.InstalledPack,
                Generation = 1,
                Metadata = new() { Name = legacyAddress.Name },
                Definition = new()
                {
                    Publisher = pack.Publisher,
                    PackName = pack.Name,
                    Version = "1.0.0",
                    Source = "fixture",
                    InstalledAt = clock.GetUtcNow(),
                    State = InstalledPackState.Installed,
                    ManagedResources = [new() { Name = parameterAddress.Name, Namespace = parameterAddress.Namespace,
                        Kind = parameterAddress.Kind, Path = "legacy.yaml", VersionToken = parameter.ETag }]
                }
            }, null, true, ct);
            var deployments = host.GetRequiredService<PackDeploymentService>();
            var application = Guid.NewGuid();
            var archive = new PackArchivePin(pack, "2.0.0", "sha256:" + new string('a', 64));
            var attempt = await deployments.BeginAsync(owner, pack, new(application, new("2.0.0", new string('a', 64)), ["managed"]), null, ct);
            var provenance = new ResourceBootstrapApplication("pack/managed", "managed", "1.0.0", application, owner, "retained.yaml");
            schema = await deployments.ReconcileVerifiedProfileResourceAsync(archive, provenance, deploymentAddress, null, null,
                token => store.PutExactAsync(owner, Schema(deploymentAddress), null, true, token), ct);
            var profile = attempt.Value.Definition.LatestAttempt.Profiles.Single();
            var native = new ResourceIdentitySnapshot(schema.Value.Uid, owner, deploymentAddress.Namespace, deploymentAddress.Kind,
                deploymentAddress.Name, schema.Value.Generation, null, schema.ETag);
            attempt = await deployments.RecordEffectAsync(owner, pack, application,
                new(Guid.NewGuid(), profile.Uid, PackDeploymentEffectKind.Managed, new(native)), attempt.ETag, ct);
            active = await deployments.FinishAsync(owner, pack, application, PackDeploymentAttemptStatus.Succeeded, attempt.ETag, ct);

            var graph = new SystemGraphQueryService([new SchemaSystemGraphContributor(store)], new ExactWorkspaceGraph(owner), clock);
            var impact = await graph.AnalyzeAsync(new(SystemGraphIds.Definition(schema.Value.Uid)), ct);
            var rootNode = impact.Nodes.Single();
            Assert.AreEqual(new SystemGraphIdentity(schema.Value.Uid, owner, deploymentAddress.Namespace, deploymentAddress.Kind,
                deploymentAddress.Name), rootNode.Identity);
            Assert.AreEqual(schema.ETag, rootNode.Evidence?.ETag);
            Assert.HasCount(0, impact.Paths);
            Assert.IsFalse(impact.GloballyComplete);
            using (governance.Push(legacyAuthority))
            {
                var denied = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => store.DeleteExactAsync(deploymentAddress, schema.ETag, ct));
                StringAssert.StartsWith(denied.Message, "resource_managed:");
            }

            var updated = await store.PutExactAsync(owner, installation.Value with
            {
                Generation = 2,
                Definition = installation.Value.Definition with { DisplayName = "Revised legacy installation" }
            }, installation.ETag, false, ct);
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => legacy.UninstallAsync(pack, new(), active.ETag, ct));
            await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => legacy.UninstallAsync(pack, new(), installation.ETag, ct));
            Assert.AreEqual(updated.ETag, (await legacy.GetExactAsync(owner, pack, ct))?.ETag);
            Assert.AreEqual(parameter.ETag, (await store.GetExactAsync<ParameterResource>(parameterAddress, ct))?.ETag);

            await legacy.UninstallAsync(pack, new(), updated.ETag, ct);
            Assert.IsNull(await legacy.GetExactAsync(owner, pack, ct));
            Assert.IsNull(await store.GetExactAsync<ParameterResource>(parameterAddress, ct));
        }

        await using var reopened = CreateHost(connection, false, actor, actor, clock);
        using var reopenedCaller = reopened.GetRequiredService<CurrentRequestContext>().Push(actor);
        var retained = (await reopened.GetRequiredService<PackDeploymentService>().GetAsync(owner, pack, ct))!;
        Assert.AreEqual(active.Value.Uid, retained.Value.Uid);
        Assert.AreEqual(active.ETag, retained.ETag);
        Assert.AreEqual(schema.Value.Uid, retained.Value.Definition.Active?.Profiles.Single().ManagedInventory.Single().Native.Uid);
        var exact = await reopened.GetRequiredService<IResourceStore>().GetExactAsync<SchemaResource>(deploymentAddress, ct);
        Assert.AreEqual(schema.ETag, exact?.ETag);
        Assert.AreEqual(schema.Value.Governance, exact?.Value.Governance);
    }

    private sealed class ExactWorkspaceGraph(ResourceScopeRef owner) : ISystemGraphAuthorization
    {
        public Task<SystemGraphReadContext> GetContextAsync(CancellationToken cancellationToken) => Task.FromResult(new SystemGraphReadContext("fixture", [owner]));

        public Task<SystemGraphAccess> EvaluateAsync(SystemGraphIdentity identity, SystemGraphReadContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new SystemGraphAccess(identity.OwnerScope == owner, identity.OwnerScope == owner));
    }
}
