using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Security.Contracts;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class BootstrapUnlistTests
{
    [TestMethod]
    public async Task SchemaPublicationUnlistUsesNativeVersionAndLeavesHistoryAndSiblingsReadable()
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (schemas, schema, publication, sibling) = await root.SeedSchemaVersionsAsync(host);
        var target = SchemaPublicationTarget(publication.Value);
        var scope = target.Address.ScopeRef;
        var ns = target.Address.Namespace;
        var parent = new ResourceLifecycleTarget(schema.Value.Uid, new(scope, ns, SchemaResourceKinds.Schema, schema.Value.Name));
        var service = root.CreateWorker(host, nativeGraph: true);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1) { Unlist = new(target) };
        var preview = await service.PreviewAsync(new([]) { DeclarativePlanOptions = options }, root.Actor, default);
        var action = preview.DeclarativePlan!.Actions.Single();
        Assert.AreNotEqual(schema.Value.Uid, target.Uid);
        Assert.AreEqual(2L, publication.Value.SchemaGeneration);
        Assert.AreEqual(1L, publication.Value.Generation);
        Assert.AreEqual(SystemGraphIds.Publication(schema.Value.Uid, publication.Value.Version), action.Unlist?.Impact.Root);
        var expectedRevision = new BootstrapCompositionDependencyRevision(target.Uid, publication.Value.Generation, publication.ETag, target.Version);
        var approvedRevision = action.ExpectedRevision;
        Assert.AreEqual(expectedRevision, approvedRevision);

        var application = await service.StartAsync(new([], preview.Digest, RequestId: Guid.NewGuid()) { DeclarativePlanOptions = options }, root.Actor, default);
        Assert.IsTrue(await service.ProcessNextAsync(default));
        var completed = (await service.GetApplicationAsync(application.Name, root.Actor, default))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, completed.Status);
        Assert.AreEqual(action.ExpectedRevision, completed.DeclarativeExecution!.Steps.Single().Receipt?.Revision);
        Assert.AreEqual(1, root.Writes);

        using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
        var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
        var unlisted = await lifecycle.FindUnlistedTargetsAsync([parent, target, SchemaPublicationTarget(sibling.Value)], default);
        CollectionAssert.AreEquivalent(new[] { target }, unlisted.ToArray());
        Assert.AreEqual(schema.ETag, (await schemas.GetExactAsync(scope, ns, schema.Value.Name, default))?.ETag);
        var versions = await schemas.ListVersionsAsync(scope, ns, schema.Value.Name, default);
        CollectionAssert.AreEqual(new[] { publication.Value.Version, sibling.Value.Version }, versions.Select(entry => entry.Value.Version).ToArray());
        var listed = await lifecycle.FilterListedAsync(versions, default);
        Assert.AreEqual(sibling.Value.Version, listed.Single().Value.Version);
        var preserved = await schemas.GetVersionAsync(scope, ns, schema.Value.Name, publication.Value.Version, default);
        Assert.AreEqual(publication.ETag, preserved?.ETag);
        Assert.AreEqual(publication.Value.DefinitionHash, preserved?.Value.DefinitionHash);
    }

    [TestMethod]
    public async Task SchemaPublicationUnlistRejectsSubstitutedOwnerScopeOrGraphPublication()
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (_, schema, publication, sibling) = await root.SeedSchemaVersionsAsync(host);
        var target = SchemaPublicationTarget(publication.Value);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1) { Unlist = new(target) };
        var service = root.CreateWorker(host, nativeGraph: true);

        var foreignScope = target with { Address = target.Address with { ScopeRef = ResourceScopeRef.Workspace(Guid.NewGuid()) } };
        var wrongScope = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(
            new([]) { DeclarativePlanOptions = options with { Unlist = new(foreignScope) } }, root.Actor, default));
        Assert.AreEqual("bootstrap_unlist_selection_invalid", wrongScope.Message);

        var wrongOwner = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(new([])
        {
            DeclarativePlanOptions = options with { Unlist = new(target with { Uid = schema.Value.Uid }) }
        }, root.Actor, default));
        Assert.AreEqual("resource_lifecycle_target_not_found", wrongOwner.Message);

        root.SetSchemaPublicationImpact(publication, graphPublicationUid: sibling.Value.Uid);
        service = root.CreateWorker(host);
        var wrongGraph = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(
            new([]) { DeclarativePlanOptions = options }, root.Actor, default));
        Assert.AreEqual("bootstrap_unlist_impact_unavailable", wrongGraph.Message);

        var store = host.GetRequiredService<IResourceStore>();
        StoredResource<SchemaVersionResource> alias;
        using (host.GetRequiredService<CurrentRequestContext>().PushSystem())
            alias = await store.CreateImmutableAsync(publication.Value with
            {
                Metadata = publication.Value.Metadata with { Name = "non-native-address" },
                Version = "3.0.0"
            }, default);
        service = root.CreateWorker(host, nativeGraph: true);
        var wrongAddress = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(new([])
        {
            DeclarativePlanOptions = options with { Unlist = new(SchemaPublicationTarget(alias.Value)) }
        }, root.Actor, default));
        Assert.AreEqual("bootstrap_unlist_target_changed", wrongAddress.Message);

        using (host.GetRequiredService<CurrentRequestContext>().PushSystem())
        {
            var parent = new ScopedResourceAddress(target.Address.ScopeRef, target.Address.Namespace, schema.Value.Kind, schema.Value.Name);
            await store.DeleteExactAsync(parent, schema.ETag, default);
            var recreated = await store.PutExactAsync(parent.ScopeRef, schema.Value, null, true, default);
            Assert.AreNotEqual(schema.Value.Uid, recreated.Value.Uid);
        }
        service = root.CreateWorker(host, nativeGraph: true);
        var replacedParent = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(
            new([]) { DeclarativePlanOptions = options }, root.Actor, default));
        Assert.AreEqual("bootstrap_unlist_target_changed", replacedParent.Message);
        Assert.AreEqual(0, root.Writes);
    }

    [TestMethod]
    public async Task SchemaPublicationUnlistRefusesAnIndependentlyGovernedPublicationOfAManagedParent()
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (_, schema, publication, _) = await root.SeedSchemaVersionsAsync(host, ResourceGovernance.Pack("fixture", "fixture.pack", "1.0.0"));
        Assert.IsNotNull(schema.Value.Governance.ManagedBy);
        Assert.IsNull(publication.Value.Governance.ManagedBy);
        var service = root.CreateWorker(host, nativeGraph: true);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1)
        { Unlist = new(SchemaPublicationTarget(publication.Value)) };

        var error = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => service.PreviewAsync(
            new([]) { DeclarativePlanOptions = options }, root.Actor, default));

        Assert.AreEqual("bootstrap_unlist_authority_required", error.Message);
        Assert.AreEqual(0, root.Writes);
    }

    [TestMethod]
    public async Task SchemaPublicationUnlistStopsOnNewImpactAfterApproval()
    {
        using var root = new TestDatabase();
        await using var host = root.Open();
        var (_, _, publication, _) = await root.SeedSchemaVersionsAsync(host);
        var target = SchemaPublicationTarget(publication.Value);
        root.SetSchemaPublicationImpact(publication);
        var service = root.CreateWorker(host);
        var options = new BootstrapDeclarativePlanOptions(BootstrapDeclarativeSelectionMode.Explicit, 1) { Unlist = new(target) };
        var preview = await service.PreviewAsync(new([]) { DeclarativePlanOptions = options }, root.Actor, default);
        var application = await service.StartAsync(new([], preview.Digest, RequestId: Guid.NewGuid()) { DeclarativePlanOptions = options }, root.Actor, default);
        root.ImpactClassification = "new-exact-consumer";

        Assert.IsTrue(await service.ProcessNextAsync(default));
        var pending = (await service.GetApplicationAsync(application.Name, root.Actor, default))!.Definition.DeclarativeExecution!.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.AwaitingApproval, pending.State);
        Assert.AreEqual("bootstrap_unlist_impact_changed", pending.Code);
        Assert.AreEqual(0, root.Writes);
        Assert.IsNull(await host.GetRequiredService<IResourceLifecycleStore>().GetAsync(target, default));
    }

    private static ResourceLifecycleTarget SchemaPublicationTarget(SchemaVersionResource value) =>
        new(value.Uid, new(value.ScopeRef!.Value, value.Namespace, value.Kind, value.Name), value.Version);

    private sealed partial class TestDatabase
    {
        public async Task<(SchemaManagementService Service, StoredResource<SchemaResource> Schema,
            StoredResource<SchemaVersionResource> Publication, StoredResource<SchemaVersionResource> Sibling)> SeedSchemaVersionsAsync(
            ServiceProvider host, ResourceGovernance? managed = null)
        {
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(default);
            var contexts = host.GetRequiredService<CurrentRequestContext>();
            var scopeResolver = host.GetRequiredService<IResourceScopeResolver>();
            var operations = new ResourceScopeOperationService(contexts, contexts, Mock.Of<IAuthorizationService>(),
                Mock.Of<IPlatformAuthorizationService>(), host.GetRequiredService<IIdentityStore>(), scopeResolver);
            var service = new SchemaManagementService(store, operations, new(scopeResolver),
                new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]), Mock.Of<ISecurityAuditWriter>(), Clock);
            using var system = contexts.PushSystem();
            var scope = ResourceScopeRef.Instance;
            var ns = new ResourceNamespace("qualification");
            const string name = "schema-unlist";
            using var authority = managed is null ? null : host.GetRequiredService<IResourceGovernanceContext>().PushExact(
                managed, new(scope, ns, SchemaResourceKinds.Schema, name));
            var draft = await service.CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = SchemaResourceKinds.Schema,
                ScopeRef = scope,
                Metadata = new() { Name = name, Namespace = ns },
                Definition = new() { DisplayName = "Fixture", Format = SchemaFormatIds.JsonSchema, Content = JsonSerializer.SerializeToElement(new { type = "object" }) }
            }, default);
            var publishedDraft = await service.PutAsync(scope, ns, name, draft.Value.Definition with { DisplayName = "Draft two" }, draft.ETag, default);
            var publication = await service.PublishAsync(scope, ns, name, "1.0.0", default);
            var sibling = await service.PublishAsync(scope, ns, name, "2.0.0", default);
            return (service, publishedDraft, publication, sibling);
        }

        public void SetSchemaPublicationImpact(StoredResource<SchemaVersionResource> publication, Guid? graphPublicationUid = null)
        {
            var value = publication.Value;
            var root = SystemGraphIds.Publication(value.SchemaUid, value.Version);
            var node = new SystemGraphNode(root, new(value.SchemaUid, value.ScopeRef!.Value, value.SchemaNamespace,
                SchemaResourceKinds.Schema, value.SchemaName), "publication", new(value.SchemaGeneration, publication.ETag, value.Version)
                { PublicationUid = graphPublicationUid ?? value.Uid });
            graph.Setup(port => port.AnalyzeAsync(It.Is<SystemGraphImpactQuery>(query => query.Root == root), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    ObserveGraphScope();
                    var paths = ImpactClassification == "observed" ? Array.Empty<SystemGraphImpactPath>()
                        : [new([root, "consumer"], [], ImpactClassification)];
                    return new SystemGraphImpactResult([node], paths, "snapshot", Clock.GetUtcNow(),
                        false, false, false, ["authorized-partial-observation"]);
                });
        }
    }
}
