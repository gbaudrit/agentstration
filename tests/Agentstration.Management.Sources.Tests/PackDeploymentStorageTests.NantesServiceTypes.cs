using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Extensions.OpenApi;
using Agentstration.Extensions.PostgreSql;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class PackDeploymentStorageTests
{
    private static async Task ConfigureNantesServiceTypesAsync(IServiceProvider native, ResourceScopeRef tenant,
        string catalogue, bool includeLocalStorage, CancellationToken token)
    {
        const string openApiId = "Agentstration.Extensions.OpenApi";
        var instance = ResourceScopeRef.Instance;
        using var system = native.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
        var store = native.GetRequiredService<IResourceStore>();
        var governance = native.GetRequiredService<IResourceGovernanceContext>();
        var access = native.GetRequiredService<IResourceAccessPolicyStore>();
        var accessPolicies = native.GetRequiredService<IResourceAccessPolicyService>();
        var use = new DescendantUsePolicy { Grants = [new(tenant, IncludeDescendants: true)] };
        var types = native.GetRequiredService<ConnectedServiceTypeManagementService>();
        var operationTypes = native.GetRequiredService<ConnectedServiceOperationTypeManagementService>();
        var storageTypes = native.GetRequiredService<StorageTypeManagementService>();
        if (includeLocalStorage)
        {
            await native.GetRequiredService<StoragePlatformResourceProvisioner>().EnsureAsync(token);
            var local = await storageTypes.GetExactAsync(instance, ResourceNamespace.Default,
                StoragePlatformResourceProvisioner.LocalTypeName, token);
            Assert.IsNotNull(local);
            using var authority = governance.Push(local.Value.Governance);
            var updated = await storageTypes.PutExactAsync(instance, local.Value.Namespace, local.Value.Name,
                local.Value.Definition with { UsePolicy = use }, local.ETag, token);
            await GrantAsync(updated.Value);
        }
        var provisioners = native.GetServices<IAepEnrollmentResourceProvisioner>();
        var postgres = await RegisterAsync("nantes-offline-postgresql", PostgreSqlStorageTypes.ExtensionId);
        var postgresNamespace = ResourceNamespace.Parse(PostgreSqlStorageTypes.ExtensionId);
        var postgresDescriptor = new AepManifest(AepProtocol.Version, new(PostgreSqlStorageTypes.ExtensionId, "Offline PostgreSQL descriptor", "1.1.0"),
            new Dictionary<string, AepCapabilityDescriptor>
            {
                [AepCapabilityNames.ConnectedServiceTypes] = new(AepProtocol.ConnectedServiceTypesCapabilityVersion),
                [AepStorageProtocol.Capability] = new(AepStorageProtocol.Version, AepStorageProtocol.BindingPath),
                [AepStorageProtocol.DocumentCapability] = new("1.0"),
                [AepStoreTypeProtocol.Capability] = new(AepStoreTypeProtocol.Version),
                [AepCapabilityNames.BoundValues] = new(AepProtocol.BoundValuesCapabilityVersion),
                [AepCapabilityNames.SecretAccess] = new(AepProtocol.SecretAccessVersion)
            }, new([], ConnectedServiceTypes: [PostgreSqlConnectedServiceType.Contribution], StorageTypes: PostgreSqlStorageTypes.Contributions,
                StoreTypes: [PostgreSqlStorageTypes.StoreType]), new([new("documents", "/mcp")]));
        Assert.IsEmpty(AepDescriptorValidator.Validate(postgresDescriptor));
        native.GetService<NantesOfflineStorageProtocol>()?.RegisterDescriptor(postgres.Definition.Endpoint, postgresDescriptor);
        await provisioners.OfType<AepStorageTypeProvisioner>().Single().ProvisionAsync(postgres, postgresDescriptor, token);
        await provisioners.OfType<AepEnrollmentConnectedServiceTypeProvisioner>().Single().ProvisionAsync(postgres, postgresDescriptor, token);
        var storageType = await storageTypes.GetExactAsync(instance, postgresNamespace, PostgreSqlStorageTypes.TypeId, token);
        Assert.IsNotNull(storageType);
        using (governance.Push(storageType.Value.Governance))
        {
            var updated = await storageTypes.PutExactAsync(instance, postgresNamespace, storageType.Value.Name,
                storageType.Value.Definition with { UsePolicy = use }, storageType.ETag, token);
            await GrantAsync(updated.Value);
        }
        var databaseType = await AllowServiceTypeAsync(postgresNamespace, PostgreSqlConnectedServiceType.Contribution.Id);
        var database = await store.GetExactAsync<ConnectedServiceResource>(new(instance, ResourceNamespace.Default,
            ConnectedServiceResourceKinds.ConnectedService, "nantes-alertes-postgresql"), token);
        Assert.IsNotNull(database);
        var databaseVersion = databaseType.Definition.Versions.Single();
        var databaseService = native.GetRequiredService<ConnectedServiceManagementService>();
        var bound = await databaseService.PutExactAsync(instance, database.Value.Namespace, database.Value.Name,
            database.Value.Definition with
            {
                Type = new()
                {
                    Type = new(databaseType.Name, instance, databaseType.Namespace),
                    TypeUid = databaseType.Uid,
                    Version = databaseVersion.Version,
                    SchemaDigest = databaseVersion.SchemaDigest
                },
                Bindings = [.. database.Value.Definition.Bindings, Literal("host", "localhost"), Literal("port", 5432),
                    Literal("database", "nantes_fixture"), Literal("username", "nantes_fixture")]
            }, database.ETag, token);
        Assert.AreEqual(ConnectedServiceAvailability.Ready, bound.Value.ObservedState?.Availability);
        await GrantAsync(bound.Value);

        var http = await AllowServiceTypeAsync(ResourceNamespace.Default, ConnectedServicePlatformResourceProvisioner.HttpTypeName);
        await AllowDiscoveryOperationTypesAsync(http);
        var openApi = await RegisterAsync("nantes-offline-openapi", openApiId);
        var openApiNamespace = ResourceNamespace.Parse(openApiId);
        var profile = Directory.CreateDirectory(Path.Combine(catalogue, "nantes-local-support"));
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "profile.yaml"), """
            apiVersion: agentstration.io/v1
            kind: BootstrapProfile
            metadata: { name: nantes-local-support }
            definition: { version: 1.0.0, targetScope: instance }
            """, token);
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "01-discovery.yaml"), OpenApiConnectedService.Flow, token);
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "02-acquisition.yaml"), OpenApiConnectedService.AcquisitionFlow, token);
        var loaded = await native.GetRequiredService<DeclarativeBootstrapService>().ApplyProfilesAsync(["nantes-local-support"], token);
        Assert.AreEqual(2, loaded);
        var openApiOptions = new AepExtensionOptions();
        OpenApiConnectedService.Contribute(openApiOptions);
        var openApiDescriptor = new AepManifest(AepProtocol.Version, new(openApiId, "Offline OpenAPI descriptor", "1.0.0"),
            new Dictionary<string, AepCapabilityDescriptor>(openApiOptions.Capabilities),
            new([], ConnectedServiceTypes: openApiOptions.ConnectedServiceTypes.ToArray(),
                ConnectedServiceOperationTypes: openApiOptions.ConnectedServiceOperationTypes.ToArray()), null);
        native.GetService<NantesCorpusFixture>()?.RegisterOpenApi(openApi.Definition.Endpoint, openApiDescriptor);
        await provisioners.OfType<AepEnrollmentConnectedServiceOperationTypeProvisioner>().Single().ProvisionAsync(openApi, openApiDescriptor, token);
        await provisioners.OfType<AepEnrollmentConnectedServiceTypeProvisioner>().Single().ProvisionAsync(openApi, openApiDescriptor, token);
        var api = await AllowServiceTypeAsync(openApiNamespace, "openapi");
        await AllowDiscoveryOperationTypesAsync(api);

        async Task<ExtensionRegistrationResource> RegisterAsync(string name, string extensionId)
        {
            var saved = await store.PutExactAsync(instance, new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                ScopeRef = instance,
                Kind = ExtensionKinds.ExtensionRegistration,
                Metadata = new() { Name = name },
                Generation = 1,
                Definition = new() { DisplayName = name, ExpectedExtensionId = extensionId, Endpoint = new Uri($"https://{name}.invalid/") }
            }, null, true, token);
            await GrantAsync(saved.Value);
            return saved.Value;
        }

        async Task<ConnectedServiceTypeResource> AllowServiceTypeAsync(ResourceNamespace ns, string name)
        {
            var current = await types.GetExactAsync(instance, ns, name, token);
            Assert.IsNotNull(current);
            using var authority = governance.Push(current.Value.Governance);
            var saved = await types.PutExactAsync(instance, ns, name, current.Value.Definition with { UsePolicy = use }, current.ETag, token);
            await GrantAsync(saved.Value);
            return saved.Value;
        }

        async Task AllowDiscoveryOperationTypesAsync(ConnectedServiceTypeResource type)
        {
            var outputs = type.Definition.Versions.Single().OperationDiscovery!.ProducedTypes;
            foreach (var output in outputs)
            {
                var ns = output.Type.Namespace!.Value;
                var current = await operationTypes.GetExactAsync(instance, ns, output.Type.Name, token);
                Assert.IsNotNull(current);
                using var authority = governance.Push(current.Value.Governance);
                var saved = await operationTypes.PutExactAsync(instance, ns, current.Value.Name,
                    current.Value.Definition with { UsePolicy = use }, current.ETag, token);
                await GrantAsync(saved.Value);
                var acquisition = saved.Value.Definition.Versions.Single(item => item.Version == output.Version).Acquisition;
                Assert.IsNotNull(acquisition);
                var flow = acquisition.Flow;
                Assert.AreEqual(instance, flow.Flow.ScopeRef);
                Assert.IsNotNull(flow.Flow.Namespace);
                var identity = new ResourceAccessIdentity(flow.FlowUid, instance, flow.Flow.Namespace.Value,
                    FlowResourceKinds.Flow, Version: flow.Version);
                var existing = await accessPolicies.GetAsync(flow.FlowUid, token);
                var grants = (existing?.Policy.Grants ?? []).Where(grant => grant.TargetScopeRef != tenant);
                await accessPolicies.PutAsync(new(identity, [.. grants, new(tenant, [ResourceAccessAction.Use], IncludeDescendants: true)]),
                    existing?.ETag, token);
            }
        }

        async Task GrantAsync(Resource value)
        {
            var current = await access.GetAsync(value.Uid, instance, token);
            var identity = new ResourceAccessIdentity(value.Uid, instance, value.Namespace, value.Kind, value.Generation);
            var grants = (current?.Policy.Grants ?? []).Where(grant => grant.TargetScopeRef != tenant).ToArray();
            await access.PutAsync(new(identity, [.. grants, new(tenant, [ResourceAccessAction.Discover, ResourceAccessAction.Use], IncludeDescendants: true)]),
                current?.ETag, token);
        }

        static ConnectedServiceValueBinding Literal<T>(string name, T value) =>
            new() { InputId = name, Kind = ConnectedServiceBindingKind.Literal, Literal = JsonSerializer.SerializeToElement(value) };
    }
}
