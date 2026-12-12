using Agentstration.ConnectedServices.Contracts;
using Agentstration.DataSpaces;
using Agentstration.Extensions.Aep;
using Agentstration.Infrastructure.Storage;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure;

internal static class StorageResourcesServiceCollectionExtensions
{
    internal static IServiceCollection AddStorageResources(this IServiceCollection services)
    {
        services.AddDataProtection();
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
        services.AddSingleton<IStorageDefinitionValidator, AscDocumentSchemaDefinitionValidator>();
        services.AddSingleton<StorageAscRemoteAdapter>();
        services.AddSingleton<DataSpaceService>();
        foreach (var permission in DataSpacePermissions.Definitions)
            services.AddSingleton(permission);
        services.AddSingleton<DataMaterializationService>();
        services.AddSingleton<DataMaterializationBindingService>();
        services.AddSingleton<IDataMaterializationSamples, DataMaterializationSamples>();
        services.AddSingleton<IDataSpaceModelFormat, CsdlDataSpaceModelFormat>();
        services.AddSingleton<StructuredDataSpaceStorage>();
        services.AddSingleton<IDataSpaceProviderValidation>(provider => provider.GetRequiredService<StructuredDataSpaceStorage>());
        services.AddSingleton<StructuredContentIngestion>();
        services.AddSingleton<IStructuredIngestion>(provider => provider.GetRequiredService<StructuredContentIngestion>());
        services.AddSingleton<IDataSpaceWriteService, DataSpaceWriteService>();
        services.AddSingleton<IDataSpaceRelatedIngestion, DataSpaceRelatedIngestion>();
        services.AddSingleton<IDataSpacePublicationQuery, DataSpacePublicationQuery>();
        services.AddSingleton<DataSpaceMaterialization>();
        services.AddSingleton<IStorageStructuredMaterialization>(provider => provider.GetRequiredService<DataSpaceMaterialization>());
        services.AddSingleton<IStorageDocumentGateway, StorageDocumentGateway>();
        services.AddSingleton<IStorageUsageProvider, DataSpaceStorageUsageProvider>();
        services.AddSingleton<IStorageContentGateway, StorageContentGateway>();
        services.AddSingleton<LocalStoragePublicationGateway>();
        services.AddSingleton<IStoragePublicationGateway, StoragePublicationGateway>();
        services.AddSingleton<IAepEnrollmentResourceProvisioner, AepStorageTypeProvisioner>();
        return services;
    }
}
