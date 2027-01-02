using Agentstration.Agents;
using Agentstration.Extensions.Aep;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Functions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Agents;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.DataSources;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Infrastructure.Sources;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Runtime.Local;
using Agentstration.Secrets.Abstractions;
using Agentstration.Sources.Contracts;
using Agentstration.Stores;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Agentstration.Work;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class RegistrationContractTests
{
    [TestMethod]
    public void InfrastructureDescriptorsHaveExplicitCardinalityAndLifetimes()
    {
        var services = CreateServices("Deterministic", false);
        Type[] graphContributors =
        [
            typeof(AgentSystemGraphContributor),
            typeof(Agentstration.Infrastructure.SystemGraph.AgentInformationGraphContributor),
            typeof(Agentstration.Systems.SystemModelGraphContributor),
            typeof(Agentstration.ConnectedServices.ConnectedServiceSystemGraphContributor),
            typeof(Agentstration.DataSources.DataSourceSystemGraphContributor),
            typeof(Agentstration.Extensions.ExtensionSystemGraphContributor),
            typeof(FlowSystemGraphContributor),
            typeof(Agentstration.Functions.FunctionSystemGraphContributor),
            typeof(Agentstration.Knowledge.KnowledgeSystemGraphContributor),
            typeof(ModelSystemGraphContributor),
            typeof(Agentstration.Schemas.SchemaSystemGraphContributor),
            typeof(Agentstration.Storage.StorageSystemGraphContributor),
            typeof(StoreSystemGraphContributor),
            typeof(ToolSystemGraphContributor),
            typeof(Agentstration.Triggers.TriggerSystemGraphContributor)
        ];
        CollectionAssert.AreEquivalent(graphContributors, services
            .Where(descriptor => descriptor.ServiceType == typeof(ISystemGraphContributor))
            .Select(descriptor => descriptor.ImplementationType).ToArray());
        Type[] identityContributors =
            [typeof(FlowResourceIdentityContributor), typeof(PackImportService.ArchiveIdentityContributor), typeof(AepOptionSetVersionRegistry.IdentityContributor)];
        CollectionAssert.AreEquivalent(identityContributors, services
            .Where(descriptor => descriptor.ServiceType == typeof(IResourceIdentityContributor))
            .Select(descriptor => descriptor.ImplementationType).ToArray());
        var contributions = new Dictionary<Type, (int Count, ServiceLifetime Lifetime)>
        {
            [typeof(Agentstration.SystemOperations.Contracts.ISystemOperationsService)] = (1, ServiceLifetime.Singleton),
            [typeof(Agentstration.SystemOperations.Contracts.ISystemOperationsAccess)] = (1, ServiceLifetime.Singleton),
            [typeof(Agentstration.SystemOperations.Contracts.ISystemOperationsEvidenceReader)] = (1, ServiceLifetime.Singleton),
            [typeof(Agentstration.Reconciliation.Contracts.IReconciliationPreviewService)] = (1, ServiceLifetime.Singleton),
            [typeof(ISystemGraphContributor)] = (graphContributors.Length, ServiceLifetime.Singleton),
            [typeof(ISecretVaultProvider)] = (2, ServiceLifetime.Singleton),
            [typeof(Agentstration.Secrets.ISecretUsageProvider)] = (2, ServiceLifetime.Singleton),
            [typeof(Agentstration.Storage.Contracts.IStorageUsageProvider)] = (4, ServiceLifetime.Singleton),
            [typeof(Agentstration.Storage.Contracts.IStorageDefinitionValidator)] = (1, ServiceLifetime.Singleton),
            [typeof(Agentstration.Stores.IStoreCollectionSchemaValidator)] = (1, ServiceLifetime.Singleton),
            [typeof(IBootstrapContributionResourceResolver)] = (4, ServiceLifetime.Singleton),
            [typeof(IBootstrapResourceHandler)] = (38, ServiceLifetime.Scoped),
            [typeof(NativeFunctionCatalogEntry)] = (7, ServiceLifetime.Singleton),
            [typeof(Agentstration.Functions.Contracts.INativeTransformationFunction)] = (7, ServiceLifetime.Singleton),
            [typeof(Agentstration.Schemas.ISchemaFormatHandler)] = (4, ServiceLifetime.Singleton),
            [typeof(IPackResourceHandler)] = (14, ServiceLifetime.Singleton),
            [typeof(ISourceCatalogHandler)] = (2, ServiceLifetime.Singleton),
            [typeof(IResourceManifestDefinitionValidator)] = (10, ServiceLifetime.Singleton),
            [typeof(IResourceIdentityContributor)] = (identityContributors.Length, ServiceLifetime.Singleton),
            [typeof(IAepEnrollmentResourceProvisioner)] = (0, ServiceLifetime.Singleton),
            [typeof(Agentstration.Parameters.IParameterUsageProvider)] = (4, ServiceLifetime.Singleton),
            [typeof(IToolExecutionEventSink)] = (3, ServiceLifetime.Singleton),
            [typeof(IInternalMcpToolDefinitionProvider)] = (63, ServiceLifetime.Singleton),
            [typeof(IInternalMcpToolHandler)] = (63, ServiceLifetime.Singleton),
            [typeof(IFlowVersionActivationGuard)] = (4, ServiceLifetime.Singleton),
            [typeof(IFlowDeletionGuard)] = (3, ServiceLifetime.Singleton),
            [typeof(IWorkExecutionScopeAccessor)] = (2, ServiceLifetime.Singleton)
        };

        foreach (var (contract, expected) in contributions)
        {
            var descriptors = services.Where(descriptor => descriptor.ServiceType == contract).ToArray();
            Assert.HasCount(expected.Count, descriptors, contract.FullName);
            Assert.IsTrue(descriptors.All(descriptor => descriptor.Lifetime == expected.Lifetime), contract.FullName);
            var directImplementations = descriptors.Where(descriptor => descriptor.ImplementationType is not null).ToArray();
            Assert.HasCount(directImplementations.Length,
                directImplementations.Select(descriptor => descriptor.ImplementationType).Distinct().ToArray(),
                $"Duplicate contribution for {contract.FullName}.");
        }

        Assert.HasCount(1, services.Where(d => d.ServiceType == typeof(IInternalMcpToolDefinitionProvider)
            && d.ImplementationType == typeof(SnapshotQueryToolDefinitionProvider)).ToArray());
        Assert.HasCount(1, services.Where(d => d.ServiceType == typeof(IInternalMcpToolHandler)
            && d.ImplementationType == typeof(SnapshotQueryMcpTool)).ToArray());

        var accidentalDuplicates = services
            .Where(descriptor => descriptor.ServiceType.Namespace?.StartsWith("Agentstration", StringComparison.Ordinal) == true)
            .GroupBy(descriptor => descriptor.ServiceType)
            .Where(group => group.Count() > 1 && !contributions.ContainsKey(group.Key))
            .Select(group => $"{group.Key.FullName}: {group.Count()}")
            .ToArray();
        Assert.HasCount(0, accidentalDuplicates, string.Join(Environment.NewLine, accidentalDuplicates));
        var bootstrapHandlers = services.Where(descriptor => descriptor.ServiceType == typeof(IBootstrapResourceHandler)).ToArray();
        Assert.HasCount(1, bootstrapHandlers.Where(descriptor => descriptor.ImplementationType == typeof(ToolDefinitionBootstrapResourceHandler)).ToArray());
        Assert.IsTrue(bootstrapHandlers.Any(descriptor => descriptor.ImplementationType == typeof(ProjectionBootstrapResourceHandler)));
        Assert.IsTrue(bootstrapHandlers.Any(descriptor => descriptor.ImplementationType == typeof(StoreProducerBootstrapResourceHandler)));
        Assert.IsTrue(bootstrapHandlers.Any(descriptor => descriptor.ImplementationType == typeof(StoreToolActivationBootstrapHandler)));
        Assert.AreEqual(ServiceLifetime.Scoped,
            services.Single(descriptor => descriptor.ServiceType == typeof(AgentBootstrapInformationBindings)).Lifetime);
        AssertSingleton<IRuntimeRunExecutionScope>(services, typeof(WorkspaceRuntimeRunExecutionScope));
        AssertSingleton<ConnectedServiceAcquisitionExecutor>(services);
        AssertSingleton<DataMaterializationService>(services);
        AssertSingleton<DataMaterializationBindingService>(services);
        AssertSingleton<KnowledgeAcquireTool>(services, typeof(KnowledgeAcquireTool));
        AssertSingleton<IDataMaterializationSamples>(services);
        AssertSingleton<ConnectedServiceBoundValues>(services);
        AssertSingleton<ICurrentRequestContext>(services);
        AssertSingleton<IRequestContextScopeFactory>(services);
        AssertSingleton<TimeProvider>(services);
        AssertSingleton<ISystemGraphQueryService>(services);
        AssertSingleton<ISystemGraphImpactService>(services);
        AssertSingleton<ISystemGraphAuthorization>(services);
        AssertSingleton<ISystemGraphReadScope>(services);
        AssertSingleton<IResourceManifestCatalog>(services);
        CollectionAssert.AreEquivalent(new Type?[]
        {
            typeof(Agentstration.Parameters.ParameterManifestDefinitionValidator),
            typeof(FlowCatalogManifestDefinitionValidator),
            typeof(Agentstration.ConnectedServices.ConnectedServiceManifestDefinitionValidator),
            typeof(Agentstration.ConnectedServices.ConnectedServiceTypeManifestDefinitionValidator),
            typeof(Agentstration.ConnectedServices.ConnectedServiceOperationTypeManifestDefinitionValidator),
            typeof(Agentstration.DataSources.DataSourceProfileManifestDefinitionValidator),
            typeof(Agentstration.Storage.StorageTypeManifestDefinitionValidator),
            typeof(Agentstration.Storage.StorageManifestDefinitionValidator),
            typeof(Agentstration.Infrastructure.Storage.StoreProfileManifestDefinitionValidator),
            typeof(ToolSetManifestDefinitionValidator)
        }, services.Where(descriptor => descriptor.ServiceType == typeof(IResourceManifestDefinitionValidator))
            .Select(descriptor => descriptor.ImplementationType).ToArray());
        var frameworkHost = services.Single(descriptor => descriptor.ServiceType == typeof(IHostedService));
        Assert.AreEqual("Microsoft.AspNetCore.DataProtection.Internal.DataProtectionHostedService", frameworkHost.ImplementationType?.FullName);
        Assert.AreEqual(ServiceLifetime.Singleton, frameworkHost.Lifetime);
        CollectionAssert.AreEqual(new Type?[]
        {
            typeof(ToolDefinitionFlowDeletionGuard),
            typeof(KnowledgeFlowDeletionGuard),
            null // EntryResourceDeletionGuard aliases its shared resource-deletion singleton.
        }, services.Where(descriptor => descriptor.ServiceType == typeof(IFlowDeletionGuard))
            .Select(descriptor => descriptor.ImplementationType).ToArray());
        CollectionAssert.AreEqual(new Type?[]
        {
            typeof(CurrentWorkExecutionScopeAccessor),
            null // WorkspaceFlowRunExecutionScope aliases its shared ambient execution scope.
        }, services.Where(descriptor => descriptor.ServiceType == typeof(IWorkExecutionScopeAccessor))
            .Select(descriptor => descriptor.ImplementationType).ToArray());
    }

    [TestMethod]
    public async Task WorkExecutionScopesRetainRequestFallbackAndAmbientLogicalScope()
    {
        var services = CreateServices("Deterministic", false);
        services.AddLogging();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var accessors = provider.GetServices<IWorkExecutionScopeAccessor>().ToArray();
        Assert.HasCount(2, accessors);
        Assert.IsInstanceOfType<CurrentWorkExecutionScopeAccessor>(accessors[0]);
        Assert.AreSame<object>(provider.GetRequiredService<IFlowRunExecutionScope>(), accessors[1]);
        var context = new RequestContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var requestScope = new FlowRunScope(context.TenantId, new WorkspaceId(context.WorkspaceId), context.PrincipalId);

        using (provider.GetRequiredService<IRequestContextScopeFactory>().Push(context))
        {
            Assert.AreEqual(requestScope, accessors[0].Current);
            Assert.IsNull(accessors[1].Current);
            var logicalScope = requestScope with { LogicalScopeRef = ResourceScopeRef.Workspace(context.WorkspaceId) };
            using (provider.GetRequiredService<IFlowRunExecutionScope>().Enter(logicalScope))
            {
                Assert.AreEqual(requestScope, accessors[0].Current);
                Assert.AreSame(logicalScope, accessors[1].Current);
                Assert.IsNotNull(accessors[1].Current?.LogicalScopeRef);
            }
            Assert.AreEqual(requestScope, accessors[0].Current);
            Assert.IsNull(accessors[1].Current);
        }
        Assert.IsNull(accessors[0].Current);
        Assert.IsNull(accessors[1].Current);
    }

    [TestMethod]
    [DataRow("Deterministic", false)]
    [DataRow("Deterministic", true)]
    [DataRow("Managed", false)]
    [DataRow("Managed", true)]
    public void ModelSelectionIsExplicitInEitherCompositionOrder(string aiProvider, bool modelsFirst)
    {
        var services = CreateServices(aiProvider, modelsFirst);
        AssertSingleton<IModelProfileReferenceValidator>(services);
        AssertSingleton<IChatClientResolver>(services,
            aiProvider == "Managed" ? typeof(ChatClientResolver) : typeof(SingleChatClientResolver));
        AssertSingleton<GenAiObservabilityOptions>(services);
        var capture = services.Where(descriptor => descriptor.ServiceType == typeof(GenAiHttpPayloadCaptureHandler)).ToArray();
        Assert.HasCount(1, capture);
        Assert.AreEqual(ServiceLifetime.Transient, capture[0].Lifetime);
        Assert.IsTrue(services.Single(descriptor => descriptor.ServiceType == typeof(GenAiObservabilityOptions))
            .ImplementationInstance is GenAiObservabilityOptions { Enabled: false });
    }

    [TestMethod]
    public void InfrastructurePreservesAnExplicitClockDefaultOverride()
    {
        var services = new ServiceCollection();
        var clock = new FixedClock();
        services.AddSingleton<TimeProvider>(clock);
        services.AddAgentstration(Path.GetTempPath(), enableHostedServices: false);
        AssertSingleton<TimeProvider>(services);
        AssertSingleton<ISystemGraphQueryService>(services);
        AssertSingleton<ISystemGraphImpactService>(services);
        AssertSingleton<ISystemGraphAuthorization>(services);
        AssertSingleton<ISystemGraphReadScope>(services);
        Assert.AreSame(clock, services.Single(descriptor => descriptor.ServiceType == typeof(TimeProvider)).ImplementationInstance);
    }

    [TestMethod]
    [DataRow("storage")]
    [DataRow("verification")]
    [DataRow("registry")]
    [DataRow("lease")]
    [DataRow("dispatch")]
    public void InvalidCompositionOptionsFailBeforeChangingDescriptors(string invalidOption)
    {
        var options = new AgentstrationCompositionOptions { DataDirectory = Path.GetTempPath() };
        options = invalidOption switch
        {
            "storage" => options with { Storage = new AgentstrationStorageOptions { Provider = "PostgreSql" } },
            "verification" => options with { SourceVerificationIndex = new SourceVerificationIndexOptions { TimeoutSeconds = 0 } },
            "registry" => options with { SourceRegistryTransport = new SourceRegistryTransportOptions { MaximumRedirects = -1 } },
            "lease" => options with { RuntimeWorkerLease = new RuntimeWorkerLeaseOptions { HeartbeatInterval = TimeSpan.Zero } },
            "dispatch" => options with { RuntimeWorkerDispatch = new RuntimeWorkerDispatchOptions { MaximumWorkerCapacity = 0 } },
            _ => throw new ArgumentOutOfRangeException(nameof(invalidOption))
        };
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(TimeProvider.System);
        var existing = services.ToArray();

        Assert.Throws<InvalidOperationException>(() => services.AddAgentstration(options));

        CollectionAssert.AreEqual(existing, services.ToArray());
    }

    private static ServiceCollection CreateServices(string aiProvider, bool modelsFirst)
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{GenAiObservabilityOptions.SectionName}:Enabled"] = "false"
        }).Build();
        if (modelsFirst) AddModels();
        services.AddAgentstration(Path.GetTempPath(),
            new AiProviderOptions(aiProvider, new Uri("http://localhost/"), "deterministic", null),
            enableHostedServices: false);
        if (!modelsFirst) AddModels();
        return services;

        void AddModels()
        {
            services.AddAgentstrationModelProviders(configuration, useManagedProfileResolver: aiProvider == "Managed");
            services.AddAgentstrationModelManagement();
        }
    }

    private static void AssertSingleton<TService>(IServiceCollection services, Type? implementation = null)
    {
        var descriptors = services.Where(descriptor => descriptor.ServiceType == typeof(TService)).ToArray();
        Assert.HasCount(1, descriptors, typeof(TService).FullName);
        Assert.AreEqual(ServiceLifetime.Singleton, descriptors[0].Lifetime, typeof(TService).FullName);
        if (implementation is not null) Assert.AreEqual(implementation, descriptors[0].ImplementationType);
    }

    private sealed class FixedClock : TimeProvider;
}
