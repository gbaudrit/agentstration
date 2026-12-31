using Agentstration.Flows.Application;
using Agentstration.Infrastructure.Runtime;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Infrastructure;

internal static class RuntimeRunsServiceCollectionExtensions
{
    internal static IServiceCollection AddAgentstrationRuntimeRuns(this IServiceCollection services, AgentstrationCompositionContext context)
    {
        var runtimeWorkerLeaseOptions = context.Options.RuntimeWorkerLease;
        var runtimeWorkerDispatchOptions = context.Options.RuntimeWorkerDispatch;
        services.AddSingleton<IRuntimeRunQueue, AwpRuntimeRunQueue>();
        services.AddSingleton<IRuntimeRunExecutionScope, WorkspaceRuntimeRunExecutionScope>();
        services.AddSingleton<ExecutionDelegationPolicy>();
        services.AddSingleton<RuntimeRunStateManager>();
        services.AddSingleton<RuntimeRunService>();
        services.TryAddSingleton(runtimeWorkerLeaseOptions ?? new RuntimeWorkerLeaseOptions());
        services.TryAddSingleton(runtimeWorkerDispatchOptions ?? new RuntimeWorkerDispatchOptions());
        services.AddSingleton<RuntimeAssignmentAvailabilitySignal>();
        services.AddSingleton<RuntimeAssignmentLeaseGuardRegistry>();
        services.AddSingleton<FlowRunTokenUsageConsolidator>();
        services.AddSingleton<IRuntimeAssignmentProjection, AwpAssignmentProjection>();
        services.AddSingleton<RuntimeWorkerAssignmentService>();
        services.TryAddSingleton(provider => context.Options.DeferredTools ?? new RuntimeDeferredToolOptions
        {
            ApprovalTimeout = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<FlowRunExecutionOptions>>().Value.InputRequestTimeout
        });
        var toolRetries = context.Options.ToolRetries ?? new();
        if (toolRetries.ModelCorrection is { IsValid: false } || toolRetries.TechnicalRetry is { IsValid: false })
            throw new InvalidOperationException("The Runtime Tool retry defaults are invalid.");
        services.TryAddSingleton(toolRetries);
        services.AddSingleton<IRuntimeDeferredPayloadProtector, RuntimeDeferredPayloadProtector>();
        services.AddSingleton<RuntimeDeferredToolExecutor>();
        services.AddSingleton<RuntimeExecutionMaterialResolver>();
        services.AddSingleton<IRuntimeExecutionMaterialResolver>(provider => provider.GetRequiredService<RuntimeExecutionMaterialResolver>());
        services.TryAddSingleton(context.Options.ReferenceProcessing);
        services.AddSingleton<ReferencePolicyEvaluator>();
        services.AddSingleton<ReferenceSimulator>();
        services.AddSingleton<IRuntimeReferencePolicies, RuntimeReferencePolicies>();
        services.AddSingleton<Agentstration.Resources.IModelInputOverrideAdmission, ModelInputOverrideAdmission>();
        services.AddSingleton<RuntimeModelInputPipeline>();
        services.AddSingleton<RuntimeReferenceRegistry>();
        services.AddSingleton<IRuntimeModelInputProcessor, RuntimeReferenceInputProcessor>();
        services.AddSingleton<RuntimeReferenceDelivery>();
        services.AddSingleton<RuntimeOutputPipeline>();
        services.AddSingleton<RuntimeReferenceFinalizer>();
        services.AddSingleton<IRuntimeFlowReferenceOutputContracts, RuntimeFlowReferenceOutputContracts>();
        services.AddSingleton<IFlowRunOutputPresentation, FlowRunReferencePresentation>();
        services.AddSingleton<IRuntimeFlowReferenceReadAuthorization, RuntimeFlowReferenceReadAuthorization>();
        services.AddSingleton<RuntimeWorkerExecutionService>();
        services.AddSingleton<IDeferredToolReplayVerifier, KnowledgeSnapshotReplayVerifier>();
        services.AddSingleton<RuntimeFlowCollectionTraversal>();
        services.AddSingleton<IRuntimeWorkerOperationGateway, RuntimeWorkerOperationGateway>();
        services.AddSingleton<RuntimeWorkerDispatchService>();
        services.AddSingleton<IRuntimeObservabilityQueryService, Runtime.RuntimeObservabilityQueryService>();
        services.AddSingleton<ExecutionMetricsQueryService>();
        services.AddSingleton<IFlowRunModelEvidence>(provider => provider.GetRequiredService<ExecutionMetricsQueryService>());
        services.AddSingleton<ExecutionComparisonService>();
        services.AddSingleton<ExecutionCausalEvidenceRecorder>();
        return services;
    }
}
