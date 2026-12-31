using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure;

internal static class PacksServiceCollectionExtensions
{
    internal static IServiceCollection AddAgentstrationPacks(this IServiceCollection services, AgentstrationCompositionContext context)
    {
        var dataDirectory = context.Options.DataDirectory;
        services.AddSingleton<IPackArchiveReader, ZipPackArchiveReader>();
        services.AddSingleton<IPackArtifactStore>(_ => new FileSystemPackArtifactStore(Path.Combine(dataDirectory, "pack-artifacts")));
        services.AddSingleton<IPackResourceHandler, ModelProviderPackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, ParameterPackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, RuntimeProfilePackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, ModelProfilePackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, ToolSetPackResourceHandler>();
        services.AddSingleton<AgentPackInformationBindings>();
        services.AddSingleton<IPackResourceHandler, AgentPackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, FlowPackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, DataMaterializationPackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, DataSourceProfilePackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, DataSourcePackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, KnowledgePackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, StoreProfilePackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, ProjectionPackResourceHandler>();
        services.AddSingleton<IPackResourceHandler, EntryPackResourceHandler>();
        services.AddSingleton<IPackWorkspaceResourceCatalog, WorkspacePackResourceCatalog>();
        services.AddSingleton<PackManagementService>();
        services.AddSingleton<PackDeploymentService>();
        services.AddSingleton<PackAuthoringService>();
        services.AddSingleton<PackCompositionService>();
        services.AddSingleton<PackSourceCatalogHandler>();
        services.AddSingleton<ISourceCatalogHandler>(provider => provider.GetRequiredService<PackSourceCatalogHandler>());
        services.AddSingleton<PackProfileCatalog>();
        services.AddSingleton<PackImportService>();
        services.AddSingleton<IResourceIdentityContributor>(provider => provider.GetRequiredService<PackImportService>());
        services.AddScoped<Agentstration.Web.Hosting.BootstrapPackCompositionReader>();
        services.AddScoped(provider => new Agentstration.Web.Hosting.BootstrapPackResourceAuthority(
            provider.GetRequiredService<Agentstration.Web.Hosting.BootstrapPackCompositionReader>(),
            provider.GetRequiredService<PackDeploymentService>()));
        services.AddScoped<Agentstration.Web.Hosting.BootstrapPackApplication>();
        services.AddSingleton<PackSourceInstallationService>();
        return services;
    }
}
