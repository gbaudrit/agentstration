using Agentstration.Aep.Client;
using Agentstration.Extensions.Aep;
using Agentstration.Identity;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Provisioning;
using Agentstration.ResourceManagement;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Infrastructure;

internal static class BootstrapServiceCollectionExtensions
{
    internal static IServiceCollection AddAgentstrationBootstrapHandlers(this IServiceCollection services)
    {
        services.AddScoped<Agentstration.Web.Hosting.BootstrapVersionHistory>();
        services.AddScoped<Agentstration.Bootstrap.Contracts.IBootstrapVersionHistory>(provider =>
            provider.GetRequiredService<Agentstration.Web.Hosting.BootstrapVersionHistory>());
        services.AddScoped<Agentstration.Bootstrap.Contracts.IBootstrapWorkspaceDestinationService,
            Agentstration.Web.Hosting.BootstrapWorkspaceDestinationService>();
        services.AddScoped<Agentstration.Bootstrap.Contracts.IBootstrapStartupModelCorrections, BootstrapStartupModelCorrectionService>();
        services.TryAddSingleton<AepEnrollmentPolicyOptions>();
        services.AddSingleton<ExtensionEnrollmentPolicyService>();
        services.AddSingleton<BootstrapExtensionReferenceResolver>();
        services.AddSingleton<IBootstrapExtensionReferenceResolver>(provider => provider.GetRequiredService<BootstrapExtensionReferenceResolver>());
        services.AddScoped<AepDeclarativeCatalogueReader>();
        services.AddSingleton<AepOptionSetVersionRegistry>();
        services.AddSingleton<Agentstration.Extensions.Contracts.IAepOptionSetVersionRegistry>(provider => provider.GetRequiredService<AepOptionSetVersionRegistry>());
        services.AddSingleton<Agentstration.ResourceManagement.Contracts.IAepOptionSetLifecycle>(provider => provider.GetRequiredService<AepOptionSetVersionRegistry>());
        services.AddSingleton<IResourceIdentityContributor, AepOptionSetVersionRegistry.IdentityContributor>();
        services.AddScoped<BootstrapAepCompositionReader>();
        services.AddScoped<BootstrapAepManagedTypes>();
        services.AddScoped<BootstrapConnectedServiceTypeReferences>();
        services.AddScoped<BootstrapAepToolMaterialization>();
        services.AddHttpClient(AepDeclarativeCatalogueReader.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(provider => AepSecureHttpMessageHandler.Create(provider.GetRequiredService<AepTransportSecurityOptions>()));
        services.AddSingleton<IBootstrapContributionResourceResolver, BootstrapToolContributionResolver>();
        services.AddSingleton<IBootstrapContributionResourceResolver, BootstrapConnectedServiceTypeContributionResolver>();
        services.AddSingleton<IBootstrapContributionResourceResolver, BootstrapStorageTypeContributionResolver>();
        services.AddSingleton<IBootstrapContributionResourceResolver, BootstrapDataSourceProfileContributionResolver>();
        services.AddScoped<IBootstrapResourceHandler, ExtensionEnrollmentPolicyBootstrapHandler>();
        services.AddScoped<IBootstrapResourceHandler, ExtensionConfigurationBootstrapHandler>();
        services.AddScoped<IBootstrapResourceHandler, ResourceAccessPolicyBootstrapHandler>();
        services.AddScoped<IBootstrapResourceHandler, TenantBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, WorkspaceBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, PrincipalDefaultContextBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ParameterBootstrapResourceHandler>();
        services.AddScoped<EditableParameterMaterializer>();
        services.AddScoped<LocalCatalogReader>();
        services.AddScoped<BootstrapCompositionCatalogReader>();
        services.AddScoped<BootstrapExistingDependencyResolver>();
        services.AddScoped<Agentstration.ResourceGraph.Contracts.IResourceGraphExternalResolver>(provider =>
            provider.GetRequiredService<BootstrapExistingDependencyResolver>());
        services.AddScoped<BootstrapCompositionDependencyPlanner>();
        services.AddScoped(provider =>
        {
            var sourceProfiles = provider.GetRequiredService<SourceBootstrapProfileLoader>();
            var packReader = provider.GetService<BootstrapPackCompositionReader>();
            return new BootstrapCompositionLoader(provider.GetRequiredService<BootstrapProfileCatalog>(),
                (pin, limit, token) => sourceProfiles.LoadAsync(pin, token, limit),
                provider.GetRequiredService<BootstrapCompositionCatalogReader>().ReadAsync,
                provider.GetRequiredService<ResourceManifestBindingPreparer>(),
                packReader is null ? null : packReader.ReadAsync,
                provider.GetRequiredService<BootstrapCompositionDependencyPlanner>(),
                aepReader: provider.GetRequiredService<BootstrapAepCompositionReader>(),
                loadProspectiveUnit: provider.GetRequiredService<BootstrapCompositionCatalogReader>().ReadForWorkspacePlanAsync,
                bundledPacks: packReader);
        });
        services.AddScoped<LocalFlowProvisioning>();
        services.AddScoped<LocalParameterProvisioning>();
        services.AddScoped<SourceParameterProvisioning>();
        services.AddScoped<BootstrapResourcePreparation>();
        services.AddScoped<IBootstrapResourceHandler, VaultBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, SecretBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, SchemaBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ConnectedServiceBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ConnectedServiceDiscoveryBootstrapHandler>();
        services.AddScoped<IBootstrapResourceHandler, ConnectedServiceTypeBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, StorageTypeBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, FunctionKindBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, TransformationSchemaExposureBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, TransformationFunctionBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, StorageBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ConnectedServiceOperationTypeBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ModelProviderBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, RuntimeProfileBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ModelProfileBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ToolDefinitionBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ToolSetBootstrapResourceHandler>();
        services.AddScoped<AgentBootstrapInformationBindings>();
        services.AddScoped<IBootstrapResourceHandler, AgentBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, FlowBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, DataSourceProfileBootstrapResourceHandler>();
        services.AddScoped<DataSourceMaterializationBootstrapBinding>();
        services.AddScoped<IBootstrapResourceHandler, DataMaterializationBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, StoreBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, StoreProfileBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, StoreToolActivationBootstrapHandler>();
        services.AddScoped<IBootstrapResourceHandler, DataSourceBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, DataSourceQueryExposureBootstrapHandler>();
        services.AddScoped<IBootstrapResourceHandler, ProjectionBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, StoreProducerBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, KnowledgeDefinitionBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, KnowledgeBindingBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, EntryBootstrapResourceHandler>();
        return services;
    }
}
