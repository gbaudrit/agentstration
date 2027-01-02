using Agentstration.Agents;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Functions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Flows;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Local;
using Agentstration.Secrets.Abstractions;
using Agentstration.Security.AspNetCoreIdentity;
using Agentstration.Sources.Contracts;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Agentstration.Web.Console;
using Agentstration.Web.Hosting;
using Agentstration.Work;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Agentstration.Web.Tests;

[TestClass]
public sealed class StandaloneRegistrationContractTests
{
    private static readonly string[] ManifestKinds =
        ["Parameter", "Flow", "ConnectedService", "ConnectedServiceType", "ConnectedServiceOperationType", "DataSourceProfile", "StorageType", "Storage", "StoreProfileDefinition", "ToolSet"];
    private static readonly Type[] IdentityContributors =
        [typeof(FlowResourceIdentityContributor), typeof(PackImportService.ArchiveIdentityContributor), typeof(AepOptionSetVersionRegistry.IdentityContributor)];

    [TestMethod]
    [DataRow("Sqlite", "Deterministic", false)]
    [DataRow("Sqlite", "Deterministic", true)]
    [DataRow("Sqlite", "Managed", false)]
    [DataRow("Sqlite", "Managed", true)]
    [DataRow("PostgreSql", "Deterministic", false)]
    [DataRow("PostgreSql", "Deterministic", true)]
    public async Task CompleteServerGraphValidatesWithoutStartingStorageOrWorkers(
        string storageProvider, string aiProvider, bool enableHostedServices)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agentstration-registration-{Guid.NewGuid():N}");
        string? testingDirectory = null;
        try
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = "Testing",
                ApplicationName = typeof(global::Program).Assembly.GetName().Name,
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Data:Directory"] = directory,
                ["AI:Provider"] = aiProvider,
                ["Agentstration:Storage:Provider"] = storageProvider,
                ["ConnectionStrings:Agentstration"] = "Host=localhost;Database=registration_contracts;Username=registration_contracts",
                ["Agentstration:Testing:HostedServicesEnabled"] = enableHostedServices.ToString(),
                ["Agentstration:Testing:OpenTelemetryEnabled"] = "false",
                ["Agentstration:Bootstrap:InitialBootstrapEnabled"] = "false"
            });
            var composition = builder.AddAgentstrationStandaloneHost();
            testingDirectory = composition.TestingDataDirectory;
            var services = builder.Services;

            string[] graphFamilies =
            [
                "agent-information", "agents", "authored-systems", "connected-services", "data-sources-and-queries",
                "extensions", "flows", "functions", "knowledge", "models-and-runtime-profiles", "schemas",
                "storage", "stores", "tools", "triggers"
            ];
            AssertProductDescriptorCardinality(services, graphFamilies.Length);
            AssertSingleDescriptor<IRuntimeRunExecutionScope>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<IModelProfileReferenceValidator>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<IChatClientResolver>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<IFlowRunEventSink>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<ISystemGraphStreamClient>(services, ServiceLifetime.Scoped);
            AssertSingleDescriptor<TimeProvider>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<GenAiObservabilityOptions>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<GenAiHttpPayloadCaptureHandler>(services, ServiceLifetime.Transient);
            AssertSingleDescriptor<IResourceStore>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<IIdentityStore>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<IWorkItemRepository>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<IFlowRepository>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<IRuntimeRunStore>(services, ServiceLifetime.Singleton);
            AssertSingleDescriptor<IResourceManifestCatalog>(services, ServiceLifetime.Singleton);

            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateOnBuild = true,
                ValidateScopes = true
            });
            CollectionAssert.AreEquivalent(ManifestKinds,
                provider.GetServices<IResourceManifestDefinitionValidator>().Select(validator => validator.Kind).ToArray());
            CollectionAssert.AreEquivalent(IdentityContributors,
                provider.GetServices<IResourceIdentityContributor>().Select(contributor => contributor.GetType()).ToArray());
            Assert.AreSame<object>(provider.GetRequiredService<IAepOptionSetVersionRegistry>(), provider.GetRequiredService<IAepOptionSetLifecycle>());
            const string snapshotRelay = "datasource.queries.execute-snapshot";
            var definition = provider.GetServices<IInternalMcpToolDefinitionProvider>()
                .Single(item => item.Definition.Name == snapshotRelay).Definition;
            var handler = provider.GetServices<IInternalMcpToolHandler>()
                .Single(item => item.Definition.Name == snapshotRelay);
            Assert.AreEqual(definition, handler.Definition);
            Assert.IsFalse(definition.ExposeThroughMcp);
            var hostedServices = provider.GetServices<IHostedService>().ToArray();
            var deferred = hostedServices.OfType<BootstrapDeferredHostedServices>().Single();
            Assert.HasCount(1, deferred.Workers.OfType<BootstrapApplicationWorker>());
            Assert.IsFalse(hostedServices.Any(service => service is BootstrapApplicationWorker));
            Assert.IsInstanceOfType<ModelProfileManagementService>(provider.GetRequiredService<IModelProfileReferenceValidator>());
            Assert.AreEqual(aiProvider == "Managed" ? typeof(ChatClientResolver) : typeof(SingleChatClientResolver),
                provider.GetRequiredService<IChatClientResolver>().GetType());
            AssertStorageProvider<IResourceStore>();
            AssertStorageProvider<IIdentityStore>();
            AssertStorageProvider<IWorkItemRepository>();
            AssertStorageProvider<IFlowRepository>();
            AssertStorageProvider<IRuntimeRunStore>();
            var contributors = provider.GetServices<ISystemGraphContributor>().ToArray();
            CollectionAssert.AreEquivalent(graphFamilies, contributors.Select(contributor => contributor.Family).ToArray());
            foreach (var contributor in contributors)
                Assert.AreEqual(contributor.Family, contributor.Coverage.Family);
            using var scope = provider.CreateScope();
            Assert.AreSame<object>(scope.ServiceProvider.GetRequiredService<ISystemExplorerClient>(), scope.ServiceProvider.GetRequiredService<ISystemGraphStreamClient>());
            var identity = scope.ServiceProvider.GetRequiredService<LocalIdentityDbContext>();
            Assert.AreEqual(storageProvider == "PostgreSql" ? "Npgsql.EntityFrameworkCore.PostgreSQL" : "Microsoft.EntityFrameworkCore.Sqlite",
                identity.Database.ProviderName);

            // Resolving descriptors does not start the scheduler, open stores or execute initialization.
            Assert.IsFalse(Directory.EnumerateFiles(directory, "*.db", SearchOption.AllDirectories).Any());
            if (testingDirectory is not null)
                Assert.IsFalse(Directory.EnumerateFiles(testingDirectory, "*.db", SearchOption.AllDirectories).Any());

            void AssertStorageProvider<TContract>() where TContract : notnull
            {
                Assert.AreEqual(ServiceLifetime.Singleton,
                    services.Single(descriptor => descriptor.ServiceType == typeof(TContract)).Lifetime);
                StringAssert.Contains(provider.GetRequiredService<TContract>().GetType().Namespace!, storageProvider);
            }
        }
        finally
        {
            if (testingDirectory is not null && Directory.Exists(testingDirectory)) Directory.Delete(testingDirectory, recursive: true);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static void AssertProductDescriptorCardinality(IServiceCollection services, int graphFamilyCount)
    {
        var contributions = new Dictionary<Type, int>
        {
            [typeof(Agentstration.Parameters.IParameterUsageProvider)] = 4,
            [typeof(Agentstration.Secrets.ISecretUsageProvider)] = 2,
            [typeof(Agentstration.Reconciliation.Contracts.IReconciliationPreviewService)] = 1,
            [typeof(ISystemGraphContributor)] = graphFamilyCount,
            [typeof(ISecretVaultProvider)] = 2,
            [typeof(Agentstration.Storage.Contracts.IStorageUsageProvider)] = 4,
            [typeof(Agentstration.Storage.Contracts.IStorageDefinitionValidator)] = 1,
            [typeof(Agentstration.Stores.IStoreCollectionSchemaValidator)] = 1,
            [typeof(IBootstrapContributionResourceResolver)] = 4,
            [typeof(IBootstrapResourceHandler)] = 39,
            [typeof(NativeFunctionCatalogEntry)] = 7,
            [typeof(Agentstration.Functions.Contracts.INativeTransformationFunction)] = 7,
            [typeof(Agentstration.Schemas.ISchemaFormatHandler)] = 4,
            [typeof(IPackResourceHandler)] = 14,
            [typeof(ISourceCatalogHandler)] = 2,
            [typeof(IResourceManifestDefinitionValidator)] = ManifestKinds.Length,
            [typeof(IResourceIdentityContributor)] = IdentityContributors.Length,
            [typeof(IAepEnrollmentResourceProvisioner)] = 0,
            [typeof(IToolExecutionEventSink)] = 3,
            [typeof(IInternalMcpToolDefinitionProvider)] = 63,
            [typeof(IInternalMcpToolHandler)] = 63,
            [typeof(IFlowVersionActivationGuard)] = 4,
            [typeof(IFlowDeletionGuard)] = 3,
            [typeof(IWorkExecutionScopeAccessor)] = 2
        };
        foreach (var (contract, count) in contributions)
        {
            var descriptors = services.Where(descriptor => descriptor.ServiceType == contract).ToArray();
            Assert.HasCount(count, descriptors, contract.FullName);
            var lifetime = contract == typeof(IBootstrapResourceHandler) ? ServiceLifetime.Scoped : ServiceLifetime.Singleton;
            Assert.IsTrue(descriptors.All(descriptor => descriptor.Lifetime == lifetime), contract.FullName);
        }
        var duplicates = services
            .Where(descriptor => descriptor.ServiceType.Namespace?.StartsWith("Agentstration", StringComparison.Ordinal) == true)
            .GroupBy(descriptor => descriptor.ServiceType)
            .Where(group => group.Count() > 1 && !contributions.ContainsKey(group.Key))
            .Select(group => $"{group.Key.FullName}: {group.Count()}")
            .ToArray();
        Assert.HasCount(0, duplicates, string.Join(Environment.NewLine, duplicates));
        AssertSingleDescriptor<ISystemGraphQueryService>(services, ServiceLifetime.Singleton);
        AssertSingleDescriptor<ISystemGraphImpactService>(services, ServiceLifetime.Singleton);
        AssertSingleDescriptor<ISystemGraphAuthorization>(services, ServiceLifetime.Singleton);
        AssertSingleDescriptor<ISystemGraphReadScope>(services, ServiceLifetime.Singleton);
    }

    private static void AssertSingleDescriptor<TService>(IServiceCollection services, ServiceLifetime lifetime)
    {
        var descriptors = services.Where(descriptor => descriptor.ServiceType == typeof(TService)).ToArray();
        Assert.HasCount(1, descriptors, typeof(TService).FullName);
        Assert.AreEqual(lifetime, descriptors[0].Lifetime, typeof(TService).FullName);
    }
}
