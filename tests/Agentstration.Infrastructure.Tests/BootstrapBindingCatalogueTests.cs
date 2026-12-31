using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Tools;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapBindingCatalogueTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SQLiteBindingTargetsRespectScopedListingAndPreserveNativeExactReads()
    {
        var directory = Directory.CreateTempSubdirectory("bootstrap-binding-catalogue-");
        var token = TestContext.CancellationToken;
        var clock = TimeProvider.System;
        try
        {
            var connection = $"Data Source={Path.Combine(directory.FullName, "catalogue.db")};Pooling=False";
            await using var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, clock);
            var store = host.GetRequiredService<IResourceStore>();
            await store.InitializeAsync(token);
            var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
            var context = host.GetRequiredService<CurrentRequestContext>();
            var identities = host.GetRequiredService<IIdentityStore>();
            var resolver = host.GetRequiredService<IResourceScopeResolver>();
            var governance = host.GetRequiredService<IResourceGovernanceContext>();
            var tenant = new Tenant(Guid.NewGuid(), "discovery-tenant", "Discovery tenant", TenantStatus.Active, clock.GetUtcNow());
            var workspace = new Workspace(Guid.NewGuid(), tenant.Id, "discovery-workspace", "Discovery workspace", WorkspaceStatus.Active, clock.GetUtcNow());
            var foreignWorkspace = workspace with { Id = Guid.NewGuid(), Name = "foreign-workspace" };
            var owner = ResourceScopeRef.Workspace(workspace.Id);
            var foreign = ResourceScopeRef.Workspace(foreignWorkspace.Id);
            var ns = ResourceNamespace.Default;
            var actor = Guid.NewGuid();
            var platform = new Mock<IPlatformAuthorizationService>();
            platform.Setup(value => value.IsPlatformAdministratorAsync(actor, token)).ReturnsAsync(true);
            var audit = Mock.Of<ISecurityAuditWriter>();
            var management = new BootstrapProfileManagementService(null!, null!, null!, identities, platform.Object, context,
                store, audit, clock, new(), lifecycleState: lifecycle);
            var authorization = Mock.Of<IAuthorizationService>();
            var scopes = new ResourceScopeOperationService(context, context, authorization, platform.Object, identities, resolver);
            var access = new ResourceAccessPolicyService(new ResourceIdentityCatalog(store, []),
                host.GetRequiredService<IResourceAccessPolicyStore>(), resolver, scopes, audit);
            var use = new DescendantResourceUseAuthorizer(resolver);
            var serviceTypes = new ConnectedServiceTypeManagementService(store, scopes, use, governance, lifecycle);
            var availability = new Mock<IStorageTypeAvailabilityProvider>();
            availability.Setup(provider => provider.IsAvailableAsync(It.IsAny<StorageTypeResource>(), It.IsAny<StorageTypeVersionDescriptor>(), token))
                .ReturnsAsync(true);
            var storageTypes = new StorageTypeManagementService(store, scopes, use, governance,
                availability.Object, context, access, context, lifecycle);
            var services = new ConnectedServiceManagementService(store, scopes, use, [], null!, null!, access, clock);
            var storages = new StorageManagementService(store, scopes, use, access, services, availability.Object, [], context,
                authorization, platform.Object, clock, lifecycle: lifecycle);
            var emptyObject = JsonSerializer.SerializeToElement(new { });
            var schema = JsonSerializer.SerializeToElement(new { type = "object" });
            var schemaDigest = StorageDigests.Schema(schema);
            var serviceVersion = new ConnectedServiceTypeVersionDescriptor("1.0.0", schemaDigest, schema, [], []);
            var storageVersion = new StorageTypeVersionDescriptor
            {
                Version = "1.0.0",
                SchemaDigest = schemaDigest,
                ConfigurationSchema = schema,
                EnvelopeSchemaDigest = schemaDigest,
                EnvelopeSchema = schema
            };

            StoredResource<ConnectedServiceResource> retiredService;
            StoredResource<ConnectedServiceTypeResource> retiredServiceType;
            StoredResource<StorageTypeResource> retiredStorageType;
            StoredResource<StorageResource> retiredStorage;
            using (context.PushSystem())
            {
                await identities.AddTenantAsync(tenant, token);
                await identities.AddWorkspaceAsync(workspace, token);
                await identities.AddWorkspaceAsync(foreignWorkspace, token);
                var serviceType = await SaveServiceTypeAsync(owner, "usable-service-type", [serviceVersion, serviceVersion with { Version = "2.0.0", Deprecated = true }]);
                retiredServiceType = await SaveServiceTypeAsync(owner, "retired-service-type", [serviceVersion]);
                var storageType = await SaveStorageTypeAsync(owner, "usable-storage-type", [storageVersion, storageVersion with { Version = "2.0.0", Deprecated = true }]);
                retiredStorageType = await SaveStorageTypeAsync(owner, "retired-storage-type", [storageVersion]);
                var retiredStorageParent = await SaveStorageTypeAsync(owner, "retired-storage-parent", [storageVersion]);
                await SaveStorageTypeAsync(foreign, "foreign-storage-type", [storageVersion]);
                foreach (var type in new Resource[] { serviceType.Value, retiredServiceType.Value })
                    await UnlistAsync(type, ResourceLifecycleKinds.ConnectedServiceTypeVersion, serviceVersion.Version);
                foreach (var type in new Resource[] { storageType.Value, retiredStorageType.Value })
                    await UnlistAsync(type, ResourceLifecycleKinds.StorageTypeVersion, storageVersion.Version);
                await UnlistAsync(retiredStorageParent.Value, StorageResourceKinds.StorageType);
                retiredStorage = await store.PutExactAsync(owner, new StorageResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = StorageResourceKinds.Storage,
                    ScopeRef = owner,
                    Generation = 1,
                    Metadata = new() { Name = "retired-storage" },
                    Definition = new()
                    {
                        DisplayName = "Retired storage",
                        Configuration = emptyObject,
                        Envelope = emptyObject,
                        Type = new()
                        {
                            Type = new(retiredStorageType.Value.Name, owner, ns),
                            TypeUid = retiredStorageType.Value.Uid,
                            Version = storageVersion.Version,
                            SchemaDigest = storageVersion.SchemaDigest,
                            ContractDigest = storageVersion.ContractDigest
                        }
                    }
                }, null, true, token);
                await UnlistAsync(retiredStorage.Value, StorageResourceKinds.Storage);

                var pin = new ConnectedServiceTypeReference
                {
                    Type = new(serviceType.Value.Name, owner, ns),
                    TypeUid = serviceType.Value.Uid,
                    Version = serviceVersion.Version,
                    SchemaDigest = serviceVersion.SchemaDigest
                };
                await SaveServiceAsync(owner, "usable-service", enabled: true);
                retiredService = await SaveServiceAsync(owner, "retired-service", enabled: true);
                await SaveServiceAsync(owner, "disabled-service", enabled: false);
                await SaveServiceAsync(foreign, "foreign-service", enabled: true);
                await UnlistAsync(retiredService.Value, ConnectedServiceResourceKinds.ConnectedService);

                await SaveToolAsync("usable-tool");
                var retiredTool = await SaveToolAsync("retired-tool");
                await UnlistAsync(retiredTool.Value, ToolResourceKinds.Tool);

                await SaveParameterAsync("usable-parameter");
                var retiredParameter = await SaveParameterAsync("retired-parameter");
                await UnlistAsync(retiredParameter.Value, ParameterResourceKinds.Parameter);

                Task<StoredResource<ToolResource>> SaveToolAsync(string name) =>
                    store.PutExactAsync(owner, new ToolResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1,
                        Kind = ToolResourceKinds.Tool,
                        ScopeRef = owner,
                        Generation = 1,
                        Metadata = new() { Name = name, Namespace = ns },
                        Definition = new() { DisplayName = name, ExternalId = name }
                    }, null, true, token);

                Task<StoredResource<ParameterResource>> SaveParameterAsync(string name) =>
                    store.PutExactAsync(owner, new ParameterResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1,
                        Kind = ParameterResourceKinds.Parameter,
                        ScopeRef = owner,
                        Generation = 1,
                        Metadata = new() { Name = name, Namespace = ns },
                        Definition = new() { DisplayName = name, ValueType = ParameterValueType.Text, Value = JsonSerializer.SerializeToElement("example") }
                    }, null, true, token);

                Task<StoredResource<ConnectedServiceResource>> SaveServiceAsync(ResourceScopeRef scope, string name, bool enabled) =>
                    store.PutExactAsync(scope, new ConnectedServiceResource
                    {
                        ApiVersion = ResourceApiVersions.CoreV1,
                        Kind = ConnectedServiceResourceKinds.ConnectedService,
                        ScopeRef = scope,
                        Generation = 1,
                        Metadata = new() { Name = name, Namespace = ns },
                        Definition = new() { DisplayName = name, Enabled = enabled, Type = pin, Options = emptyObject },
                        ObservedState = new() { Availability = ConnectedServiceAvailability.Ready, ObservedAt = clock.GetUtcNow() }
                    }, null, true, token);
            }

            var target = new BootstrapApplicationTarget(tenant.Id, workspace.Id);
            foreach (var (kind, expected) in new[]
            {
                (BootstrapBindingTargetKind.ConnectedService, "usable-service"),
                (BootstrapBindingTargetKind.ConnectedServiceType, "usable-service-type"),
                (BootstrapBindingTargetKind.StorageType, "usable-storage-type"),
                (BootstrapBindingTargetKind.Tool, "usable-tool"),
                (BootstrapBindingTargetKind.Parameter, "usable-parameter")
            })
            {
                var option = (await management.GetBindingTargetsAsync(target, kind, [], actor, token)).Single();
                Assert.AreEqual(expected, option.Name);
                Assert.AreEqual(owner, option.ScopeRef);
                Assert.IsFalse(option.Planned);
            }
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => management.GetBindingTargetsAsync(target,
                BootstrapBindingTargetKind.ConnectedService, [], Guid.NewGuid(), token));

            using var ordinary = context.Push(new RequestContext(actor, tenant.Id, workspace.Id));
            var exactService = await services.GetExactAsync(owner, ns, retiredService.Value.Name, token);
            Assert.AreEqual(retiredService.ETag, exactService!.ETag);
            Assert.AreEqual(serviceVersion.Version, exactService.Value.Definition.Type.Version);
            var exactServiceType = await serviceTypes.GetExactAsync(owner, ns, retiredServiceType.Value.Name, token);
            Assert.AreEqual(retiredServiceType.ETag, exactServiceType!.ETag);
            Assert.AreEqual(serviceVersion.Version, exactServiceType.Value.Definition.Versions.Single().Version);
            Assert.AreEqual(serviceVersion.SchemaDigest, exactServiceType.Value.Definition.Versions.Single().SchemaDigest);
            var exactStorageType = await storageTypes.GetExactAsync(owner, ns, retiredStorageType.Value.Name, token);
            Assert.AreEqual(retiredStorageType.ETag, exactStorageType!.ETag);
            Assert.AreEqual(storageVersion.ContractDigest, exactStorageType.Value.Definition.Versions.Single().ContractDigest);
            Assert.IsEmpty(await storages.ListAsync(owner, 0, 10, token));
            var exactStorage = await storages.GetExactAsync(owner, ns, retiredStorage.Value.Name, token);
            Assert.AreEqual(retiredStorage.ETag, exactStorage!.ETag);
            Assert.AreEqual(StorageAvailability.Ready, exactStorage.Value.ObservedState?.Availability);
            Assert.AreEqual(retiredStorageType.Value.Uid, exactStorage.Value.Definition.Type.TypeUid);

            Task<StoredResource<ConnectedServiceTypeResource>> SaveServiceTypeAsync(ResourceScopeRef scope, string name,
                IReadOnlyList<ConnectedServiceTypeVersionDescriptor> versions) =>
                store.PutExactAsync(scope, new ConnectedServiceTypeResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = ConnectedServiceResourceKinds.ConnectedServiceType,
                    ScopeRef = scope,
                    Generation = 1,
                    Metadata = new() { Name = name, Namespace = ns },
                    Definition = new() { DisplayName = name, PreferredVersion = versions[0].Version, Versions = versions }
                }, null, true, token);

            Task<StoredResource<StorageTypeResource>> SaveStorageTypeAsync(ResourceScopeRef scope, string name,
                IReadOnlyList<StorageTypeVersionDescriptor> versions) =>
                store.PutExactAsync(scope, new StorageTypeResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = StorageResourceKinds.StorageType,
                    ScopeRef = scope,
                    Generation = 1,
                    Metadata = new() { Name = name, Namespace = ns },
                    Definition = new() { DisplayName = name, PreferredVersion = versions[0].Version, Versions = versions }
                }, null, true, token);

            Task UnlistAsync(Resource resource, string kind, string? version = null) =>
                lifecycle.PutAsync(new(new(resource.Uid, new(resource.ScopeRef!.Value, ns, kind, resource.Name), version),
                    IsListed: false, IsDeprecated: false), null, token);
        }
        finally { directory.Delete(recursive: true); }
    }
}
