using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.DataSources;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Knowledge;
using Agentstration.Infrastructure.Sources;
using Agentstration.Knowledge;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure;

internal static class DataAndKnowledgeServiceCollectionExtensions
{
    internal static IServiceCollection AddAgentstrationDataAndKnowledge(this IServiceCollection services, AgentstrationCompositionContext context)
    {
        var enableHostedServices = context.Options.EnableHostedServices;
        services.AddSingleton(context.Options.DataSourceContent);
        services.AddSingleton<Agentstration.Flows.IFlowCompositionResolver, SourceFlowCompositionResolver>();
        services.AddSingleton<Agentstration.Infrastructure.Knowledge.SourceHistoryMaintenance>();
        services.AddSingleton<Agentstration.Artifacts.IArtifactMaterializationAdmission>(provider => provider.GetRequiredService<Agentstration.Infrastructure.Knowledge.SourceHistoryMaintenance>());
        services.AddSingleton<IDataSourceHistoryMaintenance>(provider => provider.GetRequiredService<Agentstration.Infrastructure.Knowledge.SourceHistoryMaintenance>());
        services.AddSingleton<IKnowledgeHistoryMaintenance>(provider => provider.GetRequiredService<Agentstration.Infrastructure.Knowledge.SourceHistoryMaintenance>());
        services.AddSingleton<DataSourceProfileService>();
        services.AddSingleton<DataSourceManagementService>();
        services.AddSingleton<DataSourceDatasetCompositionService>();
        services.AddSingleton<Agentstration.Flows.ISourceSequenceService, Agentstration.Flows.Application.SourceSequenceService>();
        services.AddSingleton<SourceSampleService>();
        services.AddSingleton<ISourceAuthoringSamples>(provider => provider.GetRequiredService<SourceSampleService>());
        services.AddSingleton<KnowledgePreviewService>();
        services.AddSingleton<ISourceSampleStore, SourceSampleStore>();
        if (enableHostedServices) services.AddHostedService<SourceSampleWorker>();
        services.AddSingleton<DataSourceDatasetAcquisitionService>();
        services.AddSingleton<DataSourceFlowOutcomeService>();
        services.AddSingleton<Agentstration.Storage.Contracts.IStorageUsageProvider, DataSourceStorageUsageProvider>();
        services.AddSingleton<DataSourceAcquisitionService>();
        services.AddSingleton<DataSourceDocumentAccessService>();
        services.AddSingleton<IDataSourceQueryProfile, ODataDataSourceQueryProfile>();
        services.AddSingleton<DataSourceQueryService>();
        services.AddSingleton<Agentstration.Runtime.Core.IRuntimeDirectQueryAuthority, DirectQueryReferenceAuthority>();
        services.AddSingleton<DataSourceQueryToolService>();
        services.AddSingleton<IDataSourceQueryToolResolver, DataSourceQueryToolResolver>();
        services.AddSingleton<Agentstration.Tools.IToolRelayContract, DataSourceQueryRelayContract>();
        services.AddSingleton<DataSourceDocumentToolExposureService>();
        services.AddSingleton<IDataSourceDocumentCursorProtector, DataSourceDocumentCursorProtector>();
        services.AddSingleton<IDataSourceDocumentToolResolver, DataSourceDocumentToolResolver>();
        services.AddSingleton<DataSourceDiscoveryService>();
        services.AddSingleton<DataSourceAcquisitionTargetService>();
        services.AddSingleton<ProjectionCompositionService>();
        services.AddSingleton<KnowledgeProjectionService>();
        services.AddSingleton<Agentstration.Flows.Application.IFlowRunPayloadAccess, ProjectionFlowPayloadAccess>();
        services.AddSingleton<ProjectionManagementService>();
        services.AddSingleton<KnowledgeDefinitionService>();
        services.AddSingleton<KnowledgeBindingService>();
        services.AddSingleton<KnowledgeInstanceService>();
        services.AddSingleton<KnowledgeUnitOperationTools>();
        services.AddSingleton<IKnowledgeUnitOperationTools>(provider => provider.GetRequiredService<KnowledgeUnitOperationTools>());
        services.AddSingleton<KnowledgeCollectionSourceReader>();
        services.AddSingleton<Agentstration.Flows.Application.IFlowCollectionSourceReader>(services => services.GetRequiredService<KnowledgeCollectionSourceReader>());
        services.AddSingleton<Agentstration.Flows.Application.IFlowCollectionSourceCatalog>(services => services.GetRequiredService<KnowledgeCollectionSourceReader>());
        services.AddSingleton<KnowledgeToolOfferService>();
        services.AddSingleton<KnowledgeContextProviderService>();
        services.AddSingleton<AgentKnowledgeBindings>();
        services.AddSingleton<AgentPrivateStoreBindings>();
        services.AddSingleton<IRuntimeKnowledgeAdmission, RuntimeKnowledgeAdmission>();
        services.AddSingleton<KnowledgeToolAcquisition>();
        services.AddSingleton<Agentstration.Runtime.Abstractions.IRuntimeKnowledgeToolAcquisition>(
            provider => provider.GetRequiredService<KnowledgeToolAcquisition>());
        services.AddSingleton(provider => new Lazy<Agentstration.Runtime.Abstractions.IRuntimeKnowledgeToolAcquisition>(
            provider.GetRequiredService<Agentstration.Runtime.Abstractions.IRuntimeKnowledgeToolAcquisition>));
        services.AddSingleton<Agentstration.Agents.IAgentKnowledgeBindingValidator>(provider => provider.GetRequiredService<AgentKnowledgeBindings>());
        if (enableHostedServices) services.AddHostedService<KnowledgeProjectionWorker>();
        services.AddSingleton<IKnowledgeOutputPublisher, KnowledgeOutputPublisher>();
        services.AddSingleton<Agentstration.Storage.Contracts.IStorageUsageProvider, KnowledgeStorageUsageProvider>();
        services.AddSingleton<KnowledgeRetrievalService>();
        services.AddSingleton(context.Options.KnowledgeAccess);
        services.AddSingleton<KnowledgeAccessService>();
        services.AddSingleton<KnowledgeProtectedFragments>();
        services.AddSingleton<IKnowledgeFragmentAuthority, KnowledgeFragmentAuthority>();
        services.AddSingleton<Agentstration.Runtime.Core.IRuntimeDocumentDisclosure>(provider =>
            provider.GetRequiredService<KnowledgeProtectedFragments>());
        services.AddSingleton<KnowledgeToolMetadataService>();
        services.AddSingleton<Agentstration.Runtime.Abstractions.IRuntimeAgentPresentationEnricher, KnowledgeAgentPresentationEnricher>();
        services.AddSingleton<KnowledgeAccessTokenProtector>();
        services.AddSingleton<IKnowledgeAccessTokenProtector>(provider => provider.GetRequiredService<KnowledgeAccessTokenProtector>());
        services.AddSingleton<IKnowledgeAccessLifetime>(provider => provider.GetRequiredService<KnowledgeAccessTokenProtector>());
        services.AddSingleton<IKnowledgeSnapshotContentReader, KnowledgeSnapshotContentReader>();
        services.AddSingleton<IKnowledgeAccessToolResolver, KnowledgeAccessToolResolver>();
        services.AddHttpClient<IHttpContentFetcher, SafeHttpContentFetcher>(client =>
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Agentstration-DataSources/1.0");
        }).ConfigurePrimaryHttpMessageHandler(SafeHttpContentFetcher.CreatePrimaryHandler);
        services.AddSingleton<IKnowledgeFlowResolver, KnowledgeFlowResolver>();
        services.AddSingleton<IDataSourceAcquisitionCompositionResolver, DataSourceAcquisitionCompositionResolver>();
        services.AddSingleton<IDataSourceAcquisitionFlowGateway, DataSourceAcquisitionFlowGateway>();
        services.AddSingleton<IDataSourceArtifactReferenceValidator, DataSourceArtifactReferenceValidator>();
        services.AddScoped<AepDataSourceProfileBundleInstaller>();
        services.AddSingleton<IKnowledgeProjectionInputResolver, KnowledgeProjectionInputResolver>();
        services.AddSingleton<IKnowledgeProjectionFlowGateway, KnowledgeProjectionFlowGateway>();
        services.AddSingleton<IKnowledgeRetrievalFlowGateway, KnowledgeRetrievalFlowGateway>();
        services.AddSingleton<IKnowledgeArtifactReferenceValidator, KnowledgeArtifactReferenceValidator>();
        services.AddSingleton<IKnowledgeSnapshotArtifactResolver, KnowledgeSnapshotArtifactResolver>();
        services.AddSingleton<KnowledgeSnapshotService>();
        services.AddSingleton<KnowledgeSnapshotQueryService>();
        services.AddSingleton<IDataSourceSnapshotGateway, PublishedSnapshotGateway>();
        if (enableHostedServices) services.AddHostedService<DataSourceAcquisitionRecoveryWorker>();
        services.AddSingleton<KnowledgeSourceToolExposureService>();
        return services;
    }
}
