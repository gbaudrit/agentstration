using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.SystemGraph;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.SystemGraph;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private async Task ExerciseNantesMarkerRemovalAsync(ServiceProvider host, string root, TestClock clock, RequestContext actor,
        ScopedResourceAddress address, BootstrapPackProfilePin markerPin, StoredResource<SchemaResource> marker,
        StoredResource<PackDeploymentResource> deployment, CancellationToken token)
    {
        var scope = address.ScopeRef;
        var archive = markerPin.Selection.Archive;
        var contexts = host.GetRequiredService<CurrentRequestContext>();
        var store = host.GetRequiredService<IResourceStore>();
        var deployments = host.GetRequiredService<PackDeploymentService>();
        var scopes = host.GetRequiredService<IResourceScopeOperations>();
        var identities = host.GetRequiredService<IIdentityStore>();
        var (imports, reader, _) = NantesCatalogue(host, root, clock);
        var schema = new SchemaManagementService(store, scopes, host.GetRequiredService<DescendantResourceUseAuthorizer>(),
            new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]), new FixtureAudit(), clock);
        var platform = new Mock<IPlatformAuthorizationService>();
        platform.Setup(service => service.IsPlatformAdministratorAsync(actor.PrincipalId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var externalAddress = new ScopedResourceAddress(ResourceScopeRef.Instance, ResourceNamespace.Default,
            ConnectedServiceResourceKinds.ConnectedService, "nantes-alertes-postgresql");
        StoredResource<ConnectedServiceResource>? external;
        using (contexts.PushSystem())
            external = await store.GetExactAsync<ConnectedServiceResource>(externalAddress, token);
        Assert.IsNotNull(external);
        var retained = (await imports.ListRetainedVersionsAsync(archive.Identity, 10, null, token)).Items.Single();

        var sibling = new RequestContext(actor.PrincipalId, Guid.NewGuid(), Guid.NewGuid());
        var siblingScope = ResourceScopeRef.Workspace(sibling.WorkspaceId);
        var siblingAddress = address with { ScopeRef = siblingScope };
        await SeedWorkspaceAsync(identities, sibling, token);
        var release = deployment.Value.Definition.Active!.Release;
        var application = Guid.NewGuid();
        var claim = new ResourceBootstrapApplication("qualification-marker", "qualification-marker", "1.0.0",
            application, siblingScope, "pack/qualification-marker/profiles/qualification-marker/marker.json");
        var authority = new BootstrapPackResourceAuthority(reader, deployments);
        StoredResource<SchemaResource> siblingMarker;
        StoredResource<SchemaVersionResource> siblingPublication;
        StoredResource<PackDeploymentResource> siblingDeployment;
        using (contexts.Push(sibling))
        {
            var siblingAttempt = await deployments.BeginAsync(siblingScope, archive.Identity,
                new(application, release, ["qualification-marker"]), null, token);
            var operation = new BootstrapResourceOperationContext("qualification-marker", claim.Location, BootstrapProfileScope.Workspace,
                new(sibling.TenantId, sibling.WorkspaceId));
            await authority.ReconcileAsync(markerPin, claim, siblingAddress, null, null,
                (verified, cancellation) => new SchemaBootstrapResourceHandler(schema).ApplyAsync(verified.Resource, operation, cancellation), token);
            siblingMarker = (await store.GetExactAsync<SchemaResource>(siblingAddress, token))!;
            siblingAttempt = await deployments.RecordEffectAsync(siblingScope, archive.Identity, application,
                new(Guid.NewGuid(), siblingAttempt.Value.Definition.LatestAttempt.Profiles.Single().Uid, PackDeploymentEffectKind.Managed,
                    new(Native(siblingAddress, siblingMarker))), siblingAttempt.ETag, token);
            siblingDeployment = await deployments.FinishAsync(siblingScope, archive.Identity, application,
                PackDeploymentAttemptStatus.Succeeded, siblingAttempt.ETag, token);
            siblingPublication = await schema.PublishAsync(siblingScope, siblingAddress.Namespace, siblingAddress.Name, "1.0.0", token);
            var refused = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
                Worker(siblingScope).PreviewAsync(Selection(sibling, siblingAddress, siblingMarker, siblingDeployment), actor.PrincipalId, token));
            Assert.AreEqual("bootstrap_delete_in_use", refused.Message);
        }

        var consumer = new PackIdentity("fixture", "marker-consumer");
        var consumerRelease = new PackDeploymentRelease("1.0.0", new string('b', 64));
        var borrowerApplication = Guid.NewGuid();
        var borrower = await deployments.BeginAsync(scope, consumer, new(borrowerApplication, consumerRelease, ["consumer"]), null, token);
        borrower = await deployments.RecordEffectAsync(scope, consumer, borrowerApplication,
            new(Guid.NewGuid(), borrower.Value.Definition.LatestAttempt.Profiles.Single().Uid, PackDeploymentEffectKind.Borrowed,
                new(Native(address, marker))), borrower.ETag, token);
        borrower = await deployments.FinishAsync(scope, consumer, borrowerApplication, PackDeploymentAttemptStatus.Succeeded, borrower.ETag, token);

        var worker = Worker(scope);
        var selected = Selection(actor, address, marker, deployment);
        var blocked = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => worker.PreviewAsync(selected, actor.PrincipalId, token));
        Assert.AreEqual("bootstrap_delete_in_use", blocked.Message);
        Assert.AreEqual(marker.ETag, (await store.GetExactAsync<SchemaResource>(address, token))?.ETag);
        Assert.AreEqual(deployment.ETag, (await deployments.GetAsync(scope, archive.Identity, token))?.ETag);

        var removeBorrow = Guid.NewGuid();
        borrower = await deployments.BeginAsync(scope, consumer, new(removeBorrow, consumerRelease, ["consumer"]), borrower.ETag, token);
        await deployments.FinishAsync(scope, consumer, removeBorrow, PackDeploymentAttemptStatus.Succeeded, borrower.ETag, token);
        var plan = (await worker.PreviewAsync(selected, actor.PrincipalId, token)).DeclarativePlan!;
        Assert.IsTrue(plan.CanApprove);
        var action = plan.Actions.Single();
        Assert.AreEqual("pack-schema-draft-unpublished", action.Delete?.ImpactBasis);
        Assert.IsFalse(action.Delete!.ObservedGraph.GloballyComplete);
        Assert.AreEqual(marker.ETag, action.ExpectedRevision?.ETag);
        Assert.IsNotNull(await store.GetExactAsync<SchemaResource>(address, token));

        var started = await worker.StartAsync(new([], plan.Fingerprint, Target: selected.Target, RequestId: Guid.NewGuid())
        { DeclarativePlanOptions = selected.DeclarativePlanOptions }, actor.PrincipalId, token);
        Assert.IsTrue(await worker.ProcessNextAsync(token));
        var result = (await worker.GetApplicationAsync(started.Name, actor.PrincipalId, token))!.Definition;
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, result.Status, result.Error);
        var step = result.DeclarativeExecution!.Steps.Single();
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State);
        Assert.AreEqual(action.ExpectedRevision, step.Receipt?.Revision);
        Assert.IsNull(await store.GetExactAsync<SchemaResource>(address, token));
        Assert.IsNotNull(await identities.GetWorkspaceAsync(actor.TenantId, actor.WorkspaceId, token));

        var updated = (await deployments.GetAsync(scope, archive.Identity, token))!;
        Assert.AreEqual(deployment.Value.Uid, updated.Value.Uid);
        Assert.AreEqual(release, updated.Value.Definition.Active?.Release);
        Assert.IsEmpty(updated.Value.Definition.Active!.Profiles.Single().ManagedInventory);
        var receipt = updated.Value.Definition.DefinitionRemovals!.Single();
        Assert.AreEqual(result.DeclarativeExecution.ApplicationId, receipt.ApplicationUid);
        Assert.AreEqual(step.Key, receipt.ActionKey);
        Assert.AreEqual(Native(address, marker), receipt.Native);
        var latePublication = siblingPublication.Value with
        { Uid = Guid.Empty, ScopeRef = scope, SchemaUid = marker.Value.Uid, SchemaGeneration = marker.Value.Generation };
        var stalePublish = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() =>
            ((ISchemaPublicationStore)store).CreateSchemaVersionAsync(marker, latePublication, token));
        Assert.AreEqual("The reviewed Schema draft changed before publication.", stalePublish.Message);
        Assert.IsFalse(await schema.HasPublicationsAsync(Native(address, marker), token));
        var lateBorrow = Guid.NewGuid();
        var lateAttempt = await deployments.BeginAsync(scope, consumer, new(lateBorrow, consumerRelease, ["consumer"]),
            (await deployments.GetAsync(scope, consumer, token))!.ETag, token);
        var staleBorrow = await Assert.ThrowsExactlyAsync<ResourceConcurrencyException>(() => deployments.RecordEffectAsync(scope, consumer, lateBorrow,
            new(Guid.NewGuid(), lateAttempt.Value.Definition.LatestAttempt.Profiles.Single().Uid, PackDeploymentEffectKind.Borrowed,
                new(Native(address, marker))), lateAttempt.ETag, token));
        Assert.AreEqual("The borrowed Pack definition has changed.", staleBorrow.Message);
        Assert.IsEmpty((await deployments.GetAsync(scope, consumer, token))!.Value.Definition.LatestAttempt.Effects);

        using (contexts.Push(sibling))
        {
            Assert.AreEqual(siblingMarker.ETag, (await store.GetExactAsync<SchemaResource>(siblingAddress, token))?.ETag);
            Assert.AreEqual(siblingPublication.ETag, (await schema.GetVersionAsync(siblingScope, siblingAddress.Namespace,
                siblingAddress.Name, siblingPublication.Value.Version, token))?.ETag);
            Assert.AreEqual(siblingDeployment.ETag, (await deployments.GetAsync(siblingScope, archive.Identity, token))?.ETag);
            _ = await authority.ReadVerifiedClaimAsync(markerPin, claim, siblingAddress, token);
        }
        using (contexts.PushSystem())
            Assert.AreEqual(external.ETag, (await store.GetExactAsync<ConnectedServiceResource>(externalAddress, token))?.ETag);
        var afterRemoval = (await imports.ListRetainedVersionsAsync(archive.Identity, 10, null, token)).Items.Single();
        Assert.AreEqual(retained.ImportCatalogueUid, afterRemoval.ImportCatalogueUid);
        Assert.AreEqual(archive.ArchiveDigest, afterRemoval.Archive.ArchiveDigest);
        TestContext.WriteLine("Nantes marker: refused an active borrower and a published draft, then committed the exact A removal. B, instance PostgreSQL metadata and the retained archive remain available.");

        BootstrapProfileManagementService Worker(ResourceScopeRef owner)
        {
            var graph = new SystemGraphQueryService([new SchemaSystemGraphContributor(store)], new ExactWorkspaceGraph(owner),
                clock, new SystemGraphReadScope(contexts));
            return new(null!, null!, null!, identities, platform.Object, contexts, store, new FixtureAudit(), clock, new(),
                packApplication: new(deployments, new(reader, deployments)), lifecycleImpact: graph, planSchemas: schema, packDeleteScopes: scopes);
        }

        BootstrapProfileSelection Selection(RequestContext selectedActor, ScopedResourceAddress target, StoredResource<SchemaResource> draft,
            StoredResource<PackDeploymentResource> active) => new([], new(selectedActor.TenantId, selectedActor.WorkspaceId))
            {
                DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 1)
                {
                    Delete = new(new(draft.Value.Uid, target))
                    {
                        PackDeployment = new(archive.Identity, active.Value.Uid, active.Value.Definition.Active!.Profiles.Single().Deployment.Uid)
                    }
                }
            };
    }

    private static ResourceIdentitySnapshot Native(ScopedResourceAddress address, StoredResource<SchemaResource> draft) =>
        new(draft.Value.Uid, address.ScopeRef, address.Namespace, address.Kind, address.Name, draft.Value.Generation, null, draft.ETag);
}
