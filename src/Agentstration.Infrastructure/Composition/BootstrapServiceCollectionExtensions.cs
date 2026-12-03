using Agentstration.Extensions.Aep;
using Agentstration.Identity;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Packs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Infrastructure;

internal static class BootstrapServiceCollectionExtensions
{
    internal static IServiceCollection AddAgentstrationBootstrapHandlers(this IServiceCollection services)
    {
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, Agentstration.Agents.AgentResourceGraphFamily>();
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, Agentstration.Models.ModelProfileResourceGraphFamily>();
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, Agentstration.Models.ModelProviderResourceGraphFamily>();
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, Agentstration.ConnectedServices.ConnectedServiceResourceGraphFamily>();
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, Agentstration.Storage.StorageResourceGraphFamily>();
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, Agentstration.DataSources.DataSourceResourceGraphFamily>();
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, Agentstration.Knowledge.KnowledgeSourceResourceGraphFamily>();
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, Agentstration.Schemas.SchemaResourceGraphFamily>();
        services.AddSingleton<Agentstration.ResourceGraph.Contracts.IResourceGraphFamily, DiscoveryResourceGraphFamily>();
        services.AddScoped<BootstrapResourceGraphPlanner>();
        services.AddScoped<Agentstration.Bootstrap.Contracts.IBootstrapStartupModelCorrections, BootstrapStartupModelCorrectionService>();
        services.TryAddSingleton<AepEnrollmentPolicyOptions>();
        services.AddSingleton<ExtensionEnrollmentPolicyService>();
        services.AddSingleton<IBootstrapExtensionReferenceResolver, BootstrapExtensionReferenceResolver>();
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
        services.AddScoped<IBootstrapResourceHandler, PackInstallationBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, ParameterBootstrapResourceHandler>();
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
        services.AddScoped<IBootstrapResourceHandler, ToolSetBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, AgentBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, FlowBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, DataSourceProfileBootstrapResourceHandler>();
        services.AddScoped<DataSourceMaterializationBootstrapBinding>();
        services.AddScoped<IBootstrapResourceHandler, DataMaterializationBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, DataSpaceBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, DataSourceBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, KnowledgeSourceBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, KnowledgeSourceToolExposureBootstrapResourceHandler>();
        services.AddScoped<IBootstrapResourceHandler, EntryBootstrapResourceHandler>();
        return services;
    }
}
