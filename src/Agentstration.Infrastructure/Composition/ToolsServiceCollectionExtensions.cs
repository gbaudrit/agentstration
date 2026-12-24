using Agentstration.Extensions.Aep;
using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Artifacts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.Flows;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Infrastructure.Tools;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Tools;
using Agentstration.Tools.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Infrastructure;

internal static class ToolsServiceCollectionExtensions
{
    internal static IServiceCollection AddAgentstrationTools(this IServiceCollection services)
    {
        services.AddAgentstrationMcpTools();
        services.AddSingleton<ToolManagementService>();
        services.AddSingleton<ToolAccessService>();
        services.AddSingleton<ToolAdministrationService>();
        services.AddSingleton<Agentstration.ResourceManagement.IResourceAccessRelationshipProvider, ToolSetAccessRelationships>();
        services.AddSingleton<Agentstration.ResourceManagement.IResourceAccessRelationshipProvider, Agentstration.Extensions.ExtensionResourceAccessRelationships>();
        services.AddSingleton<IAepEnrollmentResourceProvisioner, AepEnrollmentToolProvisioner>();
        services.AddSingleton<IAepEnrollmentResourceProvisioner, AepEnrollmentBundleProvisioner>();
        services.AddSingleton<IAepEnrollmentResourceProvisioner, AepEnrollmentConnectedServiceOperationTypeProvisioner>();
        services.AddSingleton<IAepEnrollmentResourceProvisioner, AepEnrollmentConnectedServiceTypeProvisioner>();
        services.AddSingleton<ToolCategoryService>();
        services.AddSingleton<ToolSetService>();
        services.AddSingleton<ToolDefinitionService>();
        services.AddSingleton<ToolRelayExecutor>();
        services.AddSingleton(provider => new Lazy<Agentstration.Secrets.Abstractions.ISecretInputResolver>(
            provider.GetRequiredService<Agentstration.Secrets.Abstractions.ISecretInputResolver>));
        services.AddSingleton(provider => new Lazy<Agentstration.Identity.ResourceScopeInventoryService>(
            provider.GetRequiredService<Agentstration.Identity.ResourceScopeInventoryService>));
        services.AddSingleton<Agentstration.Secrets.Abstractions.ISecretInputResolver, ToolSecretInputResolver>();
        services.AddSingleton<IToolDefinitionUsageReader, ToolDefinitionUsageReader>();
        services.AddSingleton<Agentstration.Parameters.IParameterUsageProvider, ToolDefinitionValueUsages>();
        services.AddSingleton<Agentstration.Secrets.ISecretUsageProvider, ToolDefinitionValueUsages>();
        services.AddSingleton<ToolExecutionHookManagementService>();
        services.AddSingleton<IToolExecutionHook, ArtifactStagingExecutionGuard>();
        services.AddSingleton<IToolExecutionHook, Agentstration.Infrastructure.Work.WorkToolSecurityAuditHook>();
        services.TryAddSingleton(new ToolExecutionCaptureOptions());
        services.AddSingleton<ToolResponseCaptures>();
        services.AddSingleton<IToolExecutionEventSink>(provider => provider.GetRequiredService<ToolResponseCaptures>());
        services.AddSingleton<IToolExecutionEventSink, RuntimeToolExecutionEventSink>();
        services.AddSingleton<IToolExecutionEventSink, FlowToolExecutionEventSink>();
        services.AddSingleton<IToolExecutionHookResolver, ManagementToolExecutionHookResolver>();
        services.AddSingleton<IToolGovernanceAuditReader, ToolGovernanceAuditReader>();
        services.AddSingleton<IToolExecutionPipeline, ToolExecutionPipeline>();
        services.AddSingleton<IFlowToolExecutor, ManagedFlowToolExecutor>();
        services.AddSingleton<IFlowToolSetResolver, ManagementFlowToolSetResolver>();
        services.AddSingleton<IToolSetDeletionGuard, ToolSetDeletionGuard>();
        services.AddSingleton<IToolDefinitionExecutor, ToolDefinitionExecutor>();
        services.AddSingleton<IToolDefinitionAcquisitionFactory, ToolDefinitionAcquisitionFactory>();
        services.AddSingleton<ToolDefinitionAcquisitionExecutor>();
        services.AddSingleton(provider => new Lazy<IToolDefinitionExecutor>(provider.GetRequiredService<IToolDefinitionExecutor>));
        return services;
    }
}
