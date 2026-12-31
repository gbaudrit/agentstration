using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Runtime.Abstractions;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure;

internal static class StorageResourcesServiceCollectionExtensions
{
    internal static IServiceCollection AddStorageResources(this IServiceCollection services)
    {
        services.AddDataProtection();
        services.AddSingleton<IResourceManifestDefinitionValidator, StorageManifestDefinitionValidator>();
        services.AddSingleton<IResourceManifestDefinitionValidator, StorageTypeManifestDefinitionValidator>();
        services.AddSingleton<StorageTypeManagementService>();
        services.AddSingleton<StorageManagementService>();
        services.AddSingleton<IStorageResolver>(provider => provider.GetRequiredService<StorageManagementService>());
        services.AddSingleton<IConnectedServiceUsageProvider, StorageConnectedServiceUsageProvider>();
        services.AddSingleton<IStorageTypeAvailabilityProvider, StorageTypeAvailabilityProvider>();
        services.AddSingleton<StoragePlatformResourceProvisioner>();
        services.AddSingleton<LocalStorageDefaultsProvisioner>();
        services.AddSingleton<LocalStoragePaths>();
        services.AddSingleton<LocalStorageObjectProvider>();
        services.AddSingleton<IStorageDefinitionValidator, LocalStorageDefinitionValidator>();
        services.AddSingleton<IStoreCollectionSchemaValidator, AscDocumentSchemaDefinitionValidator>();
        services.AddSingleton<StorageAscRemoteAdapter>();
        services.AddSingleton<StoreService>();
        services.AddSingleton<StoreProfileManagementService>();
        services.AddSingleton<IResourceManifestDefinitionValidator, StoreProfileManifestDefinitionValidator>();
        services.AddSingleton<StoreBindingService>();
        services.AddSingleton<StoreRetirementService>();
        services.AddSingleton<IStoreExecutionLeaseReader, StoreExecutionLeaseReader>();
        services.AddSingleton<StoreProducerRegistry>();
        services.AddSingleton<StoreProducerRefreshService>();
        services.AddSingleton<IStoreProducerExecution, StoreProducerExecution>();
        services.AddSingleton<StoreAllocationAdapter>();
        services.AddSingleton<IStoreAllocation>(provider => provider.GetRequiredService<StoreAllocationAdapter>());
        services.AddSingleton<StoreProfileImplementationResolver>();
        services.AddSingleton<IStoreProfileImplementationResolver>(provider => provider.GetRequiredService<StoreProfileImplementationResolver>());
        services.AddSingleton<StoreReadToolExecution>();
        services.AddSingleton(provider => new Lazy<StoreReadToolExecution>(provider.GetRequiredService<StoreReadToolExecution>));
        services.AddSingleton<StoreBoundToolInvoker>();
        services.AddSingleton<IStoreToolActivationContractReader>(provider => provider.GetRequiredService<StoreBoundToolInvoker>());
        services.AddSingleton<IRuntimeBoundToolInvoker>(provider => provider.GetRequiredService<StoreBoundToolInvoker>());
        services.AddSingleton<DataMaterializationService>();
        services.AddSingleton<DataMaterializationBindingService>();
        services.AddSingleton<IDataMaterializationSamples, DataMaterializationSamples>();
        services.AddSingleton<IStoreModelFormat, CsdlStoreModelFormat>();
        services.AddSingleton<StructuredStoreStorage>();
        services.AddSingleton<IStoreProviderValidation>(provider => provider.GetRequiredService<StructuredStoreStorage>());
        services.AddSingleton<IStructuredIngestion, StructuredContentIngestion>();
        services.AddSingleton<IStoreWriteService, StoreWriteService>();
        services.AddSingleton<IStoreRelatedIngestion, StoreRelatedIngestion>();
        services.AddSingleton<IStorePublicationQuery, StorePublicationQuery>();
        services.AddSingleton<StoreMaterialization>();
        services.AddSingleton<IStorageStructuredMaterialization>(provider => provider.GetRequiredService<StoreMaterialization>());
        services.AddSingleton<IStorageDocumentGateway, StorageDocumentGateway>();
        services.AddSingleton<IStorageUsageProvider, StoreStorageUsageProvider>();
        services.AddSingleton<IStorageContentGateway, StorageContentGateway>();
        services.AddSingleton<LocalStoragePublicationGateway>();
        services.AddSingleton<IStoragePublicationGateway, StoragePublicationGateway>();
        services.AddSingleton<IAepEnrollmentResourceProvisioner, AepStorageTypeProvisioner>();
        return services;
    }
}
