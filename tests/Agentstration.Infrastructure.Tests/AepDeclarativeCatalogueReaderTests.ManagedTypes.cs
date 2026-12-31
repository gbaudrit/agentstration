using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Agentstration.Infrastructure.Tests;

public sealed partial class AepDeclarativeCatalogueReaderTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ManagedTypePublicationUsesTheExactInstallationAndResumesWithoutRepeatingTheWrite(bool storage)
    {
        var actor = Guid.NewGuid();
        var clock = new FakeTimeProvider();
        var ns = ResourceNamespace.Parse(ExtensionId);
        var schema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
        var digest = AepSchemaDigest.Compute(schema);
        var runtimeVersion = new AepStorageTypeVersion("1.0.0", digest, schema, digest, schema, false, [],
            new(false, false, false, false), new(10, 1024, 1024), null);
        var runtime = new AepStorageTypeContribution("unit", "Fixture storage", "1.0.0", [runtimeVersion]);
        var storageVersion = AepStorageTypeProvisioner.Map(runtimeVersion,
            new(Scope, ResourceNamespace.Default, "ExtensionRegistration", "fixture"), Guid.NewGuid(), 1, "unit") with
        { Contribution = null };
        object definition = storage
            ? new StorageTypeProperties { DisplayName = "Fixture storage", PreferredVersion = "1.0.0", Versions = [storageVersion] }
            : new ConnectedServiceTypeProperties { DisplayName = "Fixture service", PreferredVersion = "1.0.0", Versions = [new("1.0.0", digest, schema, [], [])] };
        IResourceManifestDefinitionValidator validator = storage ? new StorageTypeManifestDefinitionValidator() : new ConnectedServiceTypeManifestDefinitionValidator();
        var address = new ScopedResourceAddress(Scope, ns, validator.Kind, "unit");
        using var aep = new Fixture(ProfileUnit.None, validator, definition, managed: true, storage ? runtime : null);
        var (unit, _) = await VerifiedPinsAsync(aep);
        var selection = Select([], [unit]) with { DeclarativePlanOptions = new(BootstrapDeclarativeSelectionMode.DependenciesOnly, 1) };
        using var interrupted = new CancellationTokenSource();
        var writes = 0;
        var root = Directory.CreateTempSubdirectory("bootstrap-managed-type-");
        try
        {
            var connection = $"Data Source={Path.Combine(root.FullName, "management.db")};Pooling=False";
            string application;
            string fingerprint;
            (Resource Value, string ETag) original;
            await using (var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock))
            {
                using var system = host.GetRequiredService<CurrentRequestContext>().PushSystem();
                var store = host.GetRequiredService<IResourceStore>();
                await store.InitializeAsync(default);
                var identity = host.GetRequiredService<IIdentityStore>();
                await identity.AddTenantAsync(new(Target.TenantId!.Value, "managed-types", "Managed types", TenantStatus.Active, clock.GetUtcNow()), default);
                await identity.AddWorkspaceAsync(new(Scope.TargetId!.Value, Target.TenantId.Value, "managed-types", "Managed types", WorkspaceStatus.Active, clock.GetUtcNow()), default);
                var (worker, composition) = Build(host, interrupt: true);
                using var local = composition;
                if (storage)
                {
                    aep.Transport.RuntimeStorageTypes = [runtime with { Versions = [runtimeVersion with { Limits = new(20, 1024, 1024) }] }];
                    var mismatch = (await worker.PreviewAsync(selection, actor, default)).DeclarativePlan!;
                    Assert.IsFalse(mismatch.CanApprove);
                    Assert.Contains("bootstrap_plan_managed_authority_required", mismatch.Issues.Select(issue => issue.Code));
                    Assert.IsNull(await store.GetExactAsync<StorageTypeResource>(address, default));
                    aep.Transport.RuntimeStorageTypes = [runtime];
                }
                var plan = (await worker.PreviewAsync(selection, actor, default)).DeclarativePlan!;
                Assert.IsTrue(plan.CanApprove, string.Join(", ", plan.Issues.Select(issue => issue.Code)));
                Assert.AreEqual(BootstrapDeclarativeActionKind.Create, plan.Actions.Single().Kind);
                Assert.AreEqual(ResourceManifestManagementIntent.ExtensionManaged, plan.Actions.Single().Manifest?.ManagementIntent);
                fingerprint = plan.Fingerprint;
                application = (await worker.StartAsync(new([], fingerprint, Target, RequestId: Guid.NewGuid())
                { Composition = selection.Composition, DeclarativePlanOptions = selection.DeclarativePlanOptions }, actor, default)).Name;
                await Assert.ThrowsExactlyAsync<OperationCanceledException>(() => worker.ProcessNextAsync(interrupted.Token));
                original = await ReadAsync(store);
                Assert.AreEqual(ResourceOriginKind.Extension, original.Value.Governance.Origin.Kind);
                Assert.AreEqual(ExtensionId, original.Value.Governance.Origin.Reference);
                Assert.AreEqual($"{Scope.Value}/ExtensionRegistration/default/fixture", original.Value.Governance.ManagedBy?.Reference);
                if (storage)
                {
                    var proof = ((StorageTypeResource)original.Value).Definition.Versions.Single().Contribution;
                    Assert.AreEqual(unit.Aep!.Installation.Registration.Uid, proof?.ProviderUid);
                    Assert.AreEqual(AepStorageProtocol.Digest(runtimeVersion), proof?.Digest);
                }
            }

            clock.Advance(TimeSpan.FromMinutes(3));
            await using var reopened = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock);
            using var caller = reopened.GetRequiredService<CurrentRequestContext>().PushSystem();
            var (resumed, reopenedComposition) = Build(reopened, interrupt: false);
            using var fixture = reopenedComposition;
            Assert.IsTrue(await resumed.ProcessNextAsync(default));
            var observed = (await resumed.GetApplicationAsync(application, actor, default))!.Definition;
            AssertReceipt(observed.DeclarativeExecution!, address, original.Value, original.ETag);
            var retained = (await resumed.PreviewAsync(selection, actor, default)).DeclarativePlan!;
            Assert.IsTrue(retained.CanApprove, string.Join(", ", retained.Issues.Select(issue => issue.Code)));
            Assert.AreEqual(BootstrapDeclarativeActionKind.Retain, retained.Actions.Single().Kind);
            Assert.AreEqual(original.ETag, retained.Actions.Single().ExpectedRevision?.ETag);
            Assert.AreEqual(1, writes);
        }
        finally { root.Delete(recursive: true); }

        async Task<(Resource, string)> ReadAsync(IResourceStore store)
        {
            if (storage)
            {
                var found = (await store.GetExactAsync<StorageTypeResource>(address, default))!;
                return (found.Value, found.ETag);
            }
            var service = (await store.GetExactAsync<ConnectedServiceTypeResource>(address, default))!;
            return (service.Value, service.ETag);
        }

        (BootstrapProfileManagementService Worker, CompositionFixture Composition) Build(IServiceProvider host, bool interrupt)
        {
            var context = host.GetRequiredService<CurrentRequestContext>();
            var store = host.GetRequiredService<IResourceStore>();
            var scopes = host.GetRequiredService<IResourceScopeResolver>();
            var identity = host.GetRequiredService<IIdentityStore>();
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(actor, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var permissions = new Mock<IAuthorizationService>(MockBehavior.Strict);
            permissions.Setup(value => value.EnsurePermissionAsync(It.Is<RequestContext>(request => request.PrincipalId == actor
                && request.WorkspaceId == Scope.TargetId), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            var operations = new ResourceScopeOperationService(context, context, permissions.Object, platform.Object, identity, scopes);
            var useAuthority = new DescendantResourceUseAuthorizer(scopes);
            var access = new Mock<IResourceAccessPolicyService>();
            access.Setup(value => value.EvaluateAsync(It.IsAny<ResourceAccessIdentity>(), Scope, ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ResourceAccessDecision(true, "fixture"));
            var resolver = new BootstrapExistingDependencyResolver(store, access.Object, useAuthority,
                Mock.Of<IResourceManifestBindingReferenceResolver>(MockBehavior.Strict), host.GetRequiredService<Agentstration.Agents.IAgentResourceQueries>());
            var managed = new BootstrapAepManagedTypes(aep.Reader, store);
            var composition = new CompositionFixture(aep, dependencies: new(scopes, resolver));
            IBootstrapResourceHandler handler = storage
                ? new StorageTypeBootstrapResourceHandler(new(store, operations, useAuthority, governance, Mock.Of<IStorageTypeAvailabilityProvider>(), context, access.Object, context))
                : new ConnectedServiceTypeBootstrapResourceHandler(new(store, operations, useAuthority, governance));
            var bootstrap = new DeclarativeBootstrapService(new ConfigurationBuilder().Build(), composition.Catalog,
                [new NativeEffectObserver(handler, token =>
                {
                    writes++;
                    if (interrupt) interrupted.Cancel();
                    token.ThrowIfCancellationRequested();
                })], NullLogger<DeclarativeBootstrapService>.Instance, governance: governance, compositions: composition.Loader, managedTypes: managed);
            return (new(composition.Catalog, null!, bootstrap, identity, platform.Object, context, store, Mock.Of<ISecurityAuditWriter>(), clock, new(),
                planDependencyReader: resolver, managedTypes: managed), composition);
        }
    }
}
