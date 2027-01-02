using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Packs;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using PostgreSqlContext = Agentstration.ResourceManagement.Storage.PostgreSql.ResourceManagementDbContext;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class AepDeclarativeCatalogueReaderTests
{
    [TestMethod]
    [DataRow(false, "before-effect", DisplayName = "Mixed AEP and Pack restart before native effect on SQLite")]
    [DataRow(false, "before-receipt", DisplayName = "Mixed AEP and Pack restart before receipt on SQLite")]
    [DataRow(false, "after-receipt", DisplayName = "Mixed AEP and Pack restart after receipt on SQLite")]
    [DataRow(true, "before-effect", DisplayName = "Mixed AEP and Pack restart before native effect on PostgreSQL")]
    [DataRow(true, "before-receipt", DisplayName = "Mixed AEP and Pack restart before receipt on PostgreSQL")]
    [DataRow(true, "after-receipt", DisplayName = "Mixed AEP and Pack restart after receipt on PostgreSQL")]
    public async Task ResumedMixedApplicationConfirmsBothNativeEffectsWithoutRepeatingThem(bool postgres, string interruptionPoint)
    {
        var actor = Guid.NewGuid();
        using var pack = new BootstrapBundledPackTests.Fixture();
        var target = new BootstrapApplicationTarget(pack.Tenant, pack.Workspace);
        var scope = ResourceScopeRef.Workspace(pack.Workspace);
        var clock = new FakeTimeProvider();
        var type = new ConnectedServiceTypeResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedServiceType,
            Metadata = new() { Name = "fixture-type" },
            ScopeRef = scope,
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Fixture type",
                PreferredVersion = "1.0.0",
                Versions = [new("1.0.0", "fixture-contract", JsonSerializer.SerializeToElement(new { }), [], [])]
            }
        };
        await pack.WritePackAsync("""
            apiVersion: agentstration.io/v1
            kind: Schema
            metadata: { name: caption }
            definition:
              displayName: Pack fixture schema
              format: json-schema
              content: { type: object }
            """);
        var profile = await ReadBundledPackPinAsync(pack);
        var packPin = profile.Pack!;
        var schemaAddress = new ScopedResourceAddress(scope, packPin.Selection.Archive.Identity.Namespace, SchemaResourceKinds.Schema, "caption");
        var localAddress = new ScopedResourceAddress(scope, ResourceNamespace.Parse("a-local"), SchemaResourceKinds.Schema, "local-schema");
        var sourceAddress = new ScopedResourceAddress(scope, ResourceNamespace.Parse("b-source"), SchemaResourceKinds.Schema, "source-schema");
        var serviceAddress = new ScopedResourceAddress(scope, ResourceNamespace.Default, ConnectedServiceResourceKinds.ConnectedService, "unit");
        using var interruption = new CancellationTokenSource();
        Fixture? aep = null;
        var actorAuthorized = true;
        var schemaCalls = 0;
        var serviceCalls = 0;
        var root = Directory.CreateTempSubdirectory("bootstrap-mixed-effects-");
        try
        {
            var connection = postgres ? Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_POSTGRES")
                : $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            if (string.IsNullOrWhiteSpace(connection))
                Assert.Inconclusive("Set AGENTSTRATION_TEST_POSTGRES to run PostgreSQL integration tests.");
            string applicationName;
            BootstrapDeclarativeExecution interrupted;
            StoredResource<ConnectedServiceResource>? service;
            StoredResource<SchemaResource> schema;
            StoredResource<SchemaResource> localSchema;
            StoredResource<SchemaResource> sourceSchema;
            await using (var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection!, postgres, clock))
            {
                if (postgres)
                {
                    await using var db = await host.GetRequiredService<IDbContextFactory<PostgreSqlContext>>().CreateDbContextAsync();
                    await db.Database.MigrateAsync();
                }
                using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
                var store = host.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                var identity = host.GetRequiredService<IIdentityStore>();
                await identity.AddTenantAsync(new(pack.Tenant, $"mixed-{pack.Tenant:N}", "Mixed", TenantStatus.Active, clock.GetUtcNow()), default);
                await identity.AddWorkspaceAsync(new(pack.Workspace, pack.Tenant, "mixed", "Mixed", WorkspaceStatus.Active, clock.GetUtcNow()), default);
                type = (await store.PutExactAsync(scope, type, null, true, default)).Value;
                aep = new Fixture(ProfileUnit.None, new ConnectedServiceManifestDefinitionValidator(), new ConnectedServiceProperties
                {
                    DisplayName = "AEP fixture service",
                    Type = new() { Type = new(type.Name, scope, type.Namespace), TypeUid = type.Uid, Version = "1.0.0", SchemaDigest = "fixture-contract" },
                    Options = JsonSerializer.SerializeToElement(new { })
                }, targetScope: scope);
                var (unit, _) = await VerifiedPinsAsync(aep);
                var (worker, composition, deployments) = BuildWorker(host, aep, interruptionPoint);
                using var fixture = composition;
                var (localPin, sourcePin) = await SeedProfilesAsync(composition);
                var selection = Select([profile, localPin, sourcePin], [unit]) with
                { Target = target, DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.Explicit, 4) };
                var plan = (await worker.PreviewAsync(selection, actor, default)).DeclarativePlan!;
                Assert.IsTrue(plan.CanApprove, string.Join(", ", plan.Issues.Select(issue => issue.Code + "/" + issue.ActionId)));
                Assert.HasCount(5, plan.Actions);
                Assert.AreEqual(serviceAddress.Address, plan.Actions[^1].Resource);
                var request = new ApplyBootstrapProfilesRequest([], plan.Fingerprint, target, RequestId: Guid.NewGuid())
                { Composition = selection.Composition, DeclarativePlanOptions = selection.DeclarativePlanOptions };
                applicationName = (await worker.StartAsync(request, actor, default)).Name;
                for (var index = 0; index < plan.Actions.Count - 1; index++)
                {
                    Assert.IsTrue(await worker.ProcessNextAsync(interruption.Token));
                    var step = (await worker.GetApplicationAsync(applicationName, actor, default))!.Definition.DeclarativeExecution!.Steps[index];
                    Assert.IsTrue(step.State is BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained,
                        $"{step.Id} is {step.State}: {step.Code}");
                }
                if (interruptionPoint == "after-receipt")
                    Assert.IsTrue(await worker.ProcessNextAsync(interruption.Token));
                else
                    await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => worker.ProcessNextAsync(interruption.Token));

                interrupted = (await worker.GetApplicationAsync(applicationName, actor, default))!.Definition.DeclarativeExecution!;
                schema = (await store.GetExactAsync<SchemaResource>(schemaAddress, default))!;
                localSchema = (await store.GetExactAsync<SchemaResource>(localAddress, default))!;
                sourceSchema = (await store.GetExactAsync<SchemaResource>(sourceAddress, default))!;
                service = await store.GetExactAsync<ConnectedServiceResource>(serviceAddress, default);
                Assert.AreEqual(BootstrapDeclarativeStepState.Committed, StepFor(interrupted, schemaAddress).State);
                if (interruptionPoint == "after-receipt")
                {
                    Assert.IsNotNull(service);
                    AssertReceipt(interrupted, serviceAddress, service.Value, service.ETag);
                }
                else
                {
                    Assert.AreEqual(BootstrapDeclarativeStepState.Running, StepFor(interrupted, serviceAddress).State);
                    Assert.IsNull(StepFor(interrupted, serviceAddress).Receipt);
                }
                Assert.IsNull((await deployments.GetAsync(scope, packPin.Selection.Archive.Identity, default))?.Value.Definition.Active);
            }

            clock.Advance(TimeSpan.FromMinutes(3));
            await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection!, postgres, clock);
            using var caller = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
            var (resumed, reopenedComposition, tracker) = BuildWorker(reopened, aep, null);
            using var reopenedFixture = reopenedComposition;
            var (_, reopenedSource) = await SeedProfilesAsync(reopenedComposition);
            Assert.AreEqual(reopenedSource.Source!.SnapshotUid,
                interrupted.ApprovedPlan.Profiles.Single(item => item.Source is not null).Source!.SnapshotUid);
            if (interruptionPoint == "before-effect")
            {
                Assert.IsNull(service);
                Assert.IsTrue(await resumed.ProcessNextAsync(default));
                var blocked = (await resumed.GetApplicationAsync(applicationName, actor, default))!.Definition;
                Assert.AreEqual(BootstrapApplicationStatus.Interrupted, blocked.Status);
                Assert.AreEqual("bootstrap_execution_reconciliation_required", blocked.Error);
                var execution = blocked.DeclarativeExecution!;
                Assert.AreEqual(interrupted.Fence + 1, execution.Fence);
                AssertReceipt(execution, schemaAddress, schema.Value, schema.ETag);
                AssertReceipt(execution, localAddress, localSchema.Value, localSchema.ETag);
                AssertReceipt(execution, sourceAddress, sourceSchema.Value, sourceSchema.ETag);
                Assert.AreEqual(BootstrapDeclarativeStepState.Uncertain, StepFor(execution, serviceAddress).State);
                Assert.IsNull(StepFor(execution, serviceAddress).Receipt);
                Assert.IsNull(await reopened.GetRequiredService<IResourceStore>()
                    .GetExactAsync<ConnectedServiceResource>(serviceAddress, default));
                Assert.IsNull((await tracker.GetAsync(scope, packPin.Selection.Archive.Identity, default))?.Value.Definition.Active);
                Assert.AreEqual(3, schemaCalls);
                Assert.AreEqual(0, serviceCalls);
                Assert.IsFalse(await resumed.ProcessNextAsync(default));
                return;
            }

            Assert.IsNotNull(service);
            if (interruptionPoint == "before-receipt")
            {
                actorAuthorized = false;
                Assert.IsTrue(await resumed.ProcessNextAsync(default));
                var store = reopened.GetRequiredService<IResourceStore>();
                var denied = (await store.GetAsync<BootstrapApplicationResource>(
                    new(BootstrapKinds.BootstrapApplication, applicationName), default))!.Value.Definition;
                Assert.AreEqual(BootstrapApplicationStatus.Interrupted, denied.Status);
                Assert.AreEqual("bootstrap_execution_actor_unavailable", denied.Error);
                Assert.AreEqual(interrupted.Fence, denied.DeclarativeExecution!.Fence);
                Assert.IsNull(StepFor(denied.DeclarativeExecution, serviceAddress).Receipt);
                Assert.AreEqual(service.ETag, (await store.GetExactAsync<ConnectedServiceResource>(serviceAddress, default))?.ETag);
                actorAuthorized = true;
                Assert.IsNotNull(await resumed.ResumeDeclarativeAsync(applicationName,
                    new(interrupted.ApprovedPlan.Fingerprint), actor, default));

                Assert.IsTrue(await resumed.ProcessNextAsync(default));
                var checkpoint = (await resumed.GetApplicationAsync(applicationName, actor, default))!.Definition;
                Assert.AreEqual(BootstrapApplicationStatus.Running, checkpoint.Status);
                AssertReceipt(checkpoint.DeclarativeExecution!, serviceAddress, service.Value, service.ETag);
            }

            Assert.IsTrue(await resumed.ProcessNextAsync(default));
            var result = (await resumed.GetApplicationAsync(applicationName, actor, default))!;
            Assert.AreEqual(BootstrapApplicationStatus.Succeeded, result.Definition.Status);
            var completed = result.Definition.DeclarativeExecution!;
            Assert.AreEqual(interrupted.Fence + 1, completed.Fence);
            AssertReceipt(completed, schemaAddress, schema.Value, schema.ETag);
            AssertReceipt(completed, localAddress, localSchema.Value, localSchema.ETag);
            AssertReceipt(completed, sourceAddress, sourceSchema.Value, sourceSchema.ETag);
            AssertReceipt(completed, serviceAddress, service.Value, service.ETag);
            Assert.IsFalse(await resumed.ProcessNextAsync(default));
            Assert.AreEqual(3, schemaCalls);
            Assert.AreEqual(1, serviceCalls);

            var storeAfterRestart = reopened.GetRequiredService<IResourceStore>();
            Assert.AreEqual(schema.ETag, (await storeAfterRestart.GetExactAsync<SchemaResource>(schemaAddress, default))?.ETag);
            Assert.AreEqual(localSchema.ETag, (await storeAfterRestart.GetExactAsync<SchemaResource>(localAddress, default))?.ETag);
            Assert.AreEqual(sourceSchema.ETag, (await storeAfterRestart.GetExactAsync<SchemaResource>(sourceAddress, default))?.ETag);
            Assert.AreEqual(service.ETag, (await storeAfterRestart.GetExactAsync<ConnectedServiceResource>(serviceAddress, default))?.ETag);
            Assert.IsNull(service.Value.Governance.ManagedBy);
            var storedDeployment = (await tracker.GetAsync(scope, packPin.Selection.Archive.Identity, default))!;
            var deployment = storedDeployment.Value;
            var active = deployment.Definition.Active!;
            var deployedProfile = active.Profiles.Single();
            var approvedPack = completed.ApprovedPlan.PackDeployments!.Single() with { DeploymentUid = deployment.Uid };
            Assert.IsTrue(BootstrapPackApplication.MatchesOwner(approvedPack, deployedProfile.Deployment.Uid, scope, schema.Value.Governance));
            Assert.AreEqual(packPin.Selection.Archive.ArchiveDigest[7..], active.Release.ArchiveSha256);
            Assert.AreEqual(schema.Value.Uid, deployedProfile.ManagedInventory.Single().Native.Uid);
            Assert.AreEqual(schema.ETag, deployedProfile.ManagedInventory.Single().Native.ETag);

            // A provider can enroll again while an older application remains readable.
            // Its changed registration cannot authorize another application of the old pin.
            aep.RegistrationRevision = "replacement";
            var staleSelection = result.Definition.Selection!;
            await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(
                () => resumed.PreviewAsync(staleSelection, actor, default));
            var historical = (await resumed.GetApplicationAsync(applicationName, actor, default))!;
            Assert.AreEqual(result.ETag, historical.ETag);
            Assert.AreEqual(completed.ApprovedPlan.Fingerprint, historical.Definition.DeclarativeExecution!.ApprovedPlan.Fingerprint);
            AssertReceipt(historical.Definition.DeclarativeExecution, serviceAddress, service.Value, service.ETag);
            Assert.AreEqual(service.ETag, (await storeAfterRestart.GetExactAsync<ConnectedServiceResource>(serviceAddress, default))?.ETag);
            Assert.AreEqual(storedDeployment.ETag, (await tracker.GetAsync(scope, packPin.Selection.Archive.Identity, default))?.ETag);
            Assert.AreEqual(1, serviceCalls);
        }
        finally
        {
            aep?.Dispose();
            root.Delete(recursive: true);
        }

        async Task<(BootstrapPinnedProfile Local, BootstrapPinnedProfile Source)> SeedProfilesAsync(CompositionFixture composition)
        {
            var local = await composition.WriteProfileAsync("native-local", SchemaYaml(localAddress));
            var source = await composition.WriteProfileAsync("native-source", SchemaYaml(sourceAddress), source: true);
            return (local, source);
        }

        static string SchemaYaml(ScopedResourceAddress address) => $$"""
            apiVersion: agentstration.io/v1
            kind: Schema
            metadata: { name: {{address.Name}}, namespace: {{address.Namespace.Value}} }
            definition:
              displayName: {{address.Name}}
              format: json-schema
              content: { type: object }
            """;

        (BootstrapProfileManagementService Worker, CompositionFixture Composition, PackDeploymentService Deployments)
            BuildWorker(IServiceProvider host, Fixture catalogue, string? stopAt)
        {
            var context = host.GetRequiredService<CurrentRequestContext>();
            var store = host.GetRequiredService<IResourceStore>();
            var scopes = host.GetRequiredService<IResourceScopeResolver>();
            var identities = host.GetRequiredService<IIdentityStore>();
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            var useAuthority = new DescendantResourceUseAuthorizer(scopes);
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(() => actorAuthorized);
            var permissions = new Mock<IAuthorizationService>(MockBehavior.Strict);
            permissions.Setup(value => value.EnsurePermissionAsync(It.Is<RequestContext>(request => request.PrincipalId == actor
                && request.WorkspaceId == pack.Workspace), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            var operations = new ResourceScopeOperationService(context, context, permissions.Object, platform.Object, identities, scopes);
            var access = new Mock<IResourceAccessPolicyService>(MockBehavior.Strict);
            var typeRevision = new ResourceAccessIdentity(type.Uid, scope, type.Namespace, type.Kind, type.Generation);
            access.Setup(value => value.EvaluateAsync(typeRevision, scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceAccessDecision(true, "fixture"));
            access.Setup(value => value.EvaluateReadOnlyAsync(typeRevision, scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceAccessDecision(true, "fixture"));
            var secrets = Mock.Of<ISecretResolver>(MockBehavior.Strict);
            var audit = Mock.Of<ISecurityAuditWriter>();
            var typedService = new ConnectedServiceManagementService(store, operations, useAuthority, [], Mock.Of<IParameterResolver>(),
                secrets, access.Object, clock, context);
            var schemaService = new SchemaManagementService(store, operations, useAuthority,
                new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]), audit, clock);
            var resolver = new BootstrapExistingDependencyResolver(store, access.Object, useAuthority,
                Mock.Of<IResourceManifestBindingReferenceResolver>(MockBehavior.Strict), host.GetRequiredService<Agentstration.Agents.IAgentResourceQueries>());
            var composition = new CompositionFixture(catalogue, pack.Reader, new(scopes, resolver));
            var bootstrap = new DeclarativeBootstrapService(new ConfigurationBuilder().Build(), composition.Catalog,
                [new NativeEffectObserver(new SchemaBootstrapResourceHandler(schemaService), _ => schemaCalls++),
                 new NativeEffectObserver(new ConnectedServiceBootstrapResourceHandler(typedService), token =>
                 {
                     serviceCalls++;
                     if (stopAt == "before-receipt") interruption.Cancel();
                     token.ThrowIfCancellationRequested();
                 }, token =>
                 {
                     if (stopAt == "before-effect") interruption.Cancel();
                     token.ThrowIfCancellationRequested();
                 })], NullLogger<DeclarativeBootstrapService>.Instance, governance: governance, compositions: composition.Loader);
            var deployments = new PackDeploymentService(store, operations, useAuthority, governance, clock);
            return (new(composition.Catalog, null!, bootstrap, identities, platform.Object, context, store, audit, clock, new(),
                planDependencyReader: resolver, packApplication: new(deployments, new(pack.Reader, deployments))), composition, deployments);
        }
    }

    private static BootstrapDeclarativeStep StepFor(BootstrapDeclarativeExecution execution, ScopedResourceAddress address) =>
        execution.Steps.Single(step => step.Id == execution.ApprovedPlan.Actions.Single(action => action.Resource == address.Address).Id);

    private static void AssertReceipt(BootstrapDeclarativeExecution execution, ScopedResourceAddress address, Resource resource, string etag)
    {
        var step = StepFor(execution, address);
        Assert.AreEqual(BootstrapDeclarativeStepState.Committed, step.State);
        Assert.AreEqual(1, step.Attempts);
        Assert.AreEqual(step.Key, step.Receipt?.ActionKey);
        Assert.AreEqual(address, step.Receipt?.Address);
        Assert.AreEqual(new BootstrapCompositionDependencyRevision(resource.Uid, resource.Generation, etag, null), step.Receipt?.Revision);
        Assert.AreEqual(execution.ApplicationId, resource.Governance.AppliedBy?.ApplicationId);
    }

    private sealed class NativeEffectObserver(IBootstrapResourceHandler handler, Action<CancellationToken> afterApply,
        Action<CancellationToken>? beforeApply = null) : IBootstrapResourceHandler
    {
        public string Kind => handler.Kind;
        public BootstrapProfileScope Scope => handler.Scope;
        public bool SupportsProfileScope(BootstrapProfileScope scope) => handler.SupportsProfileScope(scope);
        public Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
            BootstrapPlanningContext planning, CancellationToken cancellationToken) => handler.PlanAsync(resource, operation, planning, cancellationToken);

        public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
            CancellationToken cancellationToken)
        {
            beforeApply?.Invoke(cancellationToken);
            var result = await handler.ApplyAsync(resource, operation, cancellationToken);
            afterApply(cancellationToken);
            return result;
        }
    }
}
