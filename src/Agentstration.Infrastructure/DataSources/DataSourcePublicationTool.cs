using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSpaces;
using Agentstration.Flows;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.DataSources;

internal sealed class DataSourcePublicationTool(string phase, DataSourceDatasetAcquisitionService acquisitions,
    IFlowRepository runs, ICurrentRequestContext current, TimeProvider clock, Agentstration.Flows.Application.IFlowRunEventSink events,
    DataSourceContentOptions options) : IInternalMcpToolHandler
{
    public InternalMcpToolDefinition Definition { get; } = CreateDefinition(phase);

    internal static InternalMcpToolDefinition CreateDefinition(string phase) => new("data-source.publication." + phase,
        "data-source.publication." + phase, null, JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { acquisitionId = new { type = "string", minLength = 1, maxLength = 128 } },
            required = new[] { "acquisitionId" },
            additionalProperties = false
        }), JsonSerializer.SerializeToElement(new { type = "object" }), ExposeThroughMcp: false);

    public async Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken token)
    {
        if (invocation.CallerKind != ToolDefinitionCallerKind.Flow || invocation.RunId is null
            || invocation.FlowStepId != "publication-" + phase || current.Current.PrincipalId != invocation.PrincipalId
            || current.Current.WorkspaceId != invocation.WorkspaceId.Value || current.Current.TenantId != invocation.TenantId)
            throw new DataSourceAcquisitionException("data_source_publication_execution_denied", "Publication requires its accepted Flow step.");
        var scope = ResourceScopeRef.Workspace(current.Current.WorkspaceId);
        var id = invocation.Arguments.GetProperty("acquisitionId").GetString()!;
        var prior = await runs.GetRunExactAsync(scope, invocation.RunId, token);
        var progress = prior?.Value.Steps.Single(value => value.StepName == invocation.FlowStepId).OperationProgress;
        var previousAttempts = progress?.Attempt ?? 0;
        var lastProviderCode = progress?.ErrorCode;
        var lastProviderMessage = progress?.ErrorMessage;
        for (var attempt = previousAttempts + 1; ; attempt++)
        {
            await SetProgressAsync(scope, invocation.RunId, invocation.FlowStepId, "Active", attempt, null, null, token);
            try
            {
                await acquisitions.ExecutePublicationStepAsync(id, invocation.RunId, phase, token);
                return JsonSerializer.SerializeToElement(new { acquisitionId = id, phase });
            }
            catch (StorageException error) when (attempt < options.MaximumPublicationAttempts && error.StatusCode is 503 or 504)
            {
                lastProviderCode = error.Code;
                lastProviderMessage = error.IsPublicDiagnostic ? error.Message : null;
                await SetProgressAsync(scope, invocation.RunId, invocation.FlowStepId, "WaitingForProvider", attempt, lastProviderCode, lastProviderMessage, token);
            }
            catch (Agentstration.ResourceManagement.ResourceConcurrencyException) when (attempt < options.MaximumPublicationAttempts)
            {
                // Re-read the committed receipt. A competing recovery can never change publication identity.
                await SetProgressAsync(scope, invocation.RunId, invocation.FlowStepId, "WaitingForPublication", attempt, lastProviderCode, lastProviderMessage, token);
            }
            catch (StorageException error)
            {
                var message = error.IsPublicDiagnostic ? error.Message : DataSpaceProviderDiagnostics.Message(error.Code) ?? "Storage publication failed.";
                throw new ToolDefinitionInvocationException(error.Code, message);
            }
            catch (DataSourceAcquisitionException error)
            {
                var message = error.Code is "structured_ingestion_input_limit" or "structured_ingestion_logical_limit"
                    or "structured_ingestion_request_limit" or "structured_ingestion_records_limit" or "data_source_write_outcome_unknown"
                    ? error.Message : DataSpaceProviderDiagnostics.Message(error.Code) ?? "The accepted publication is unavailable or no longer authorized.";
                if (error.Code == "data_source_write_outcome_unknown" && (lastProviderMessage ?? DataSpaceProviderDiagnostics.Message(lastProviderCode)) is { } cause)
                    message += " Last provider error: " + cause;
                throw new ToolDefinitionInvocationException(error.Code, message);
            }
            await Task.Delay(RetryDelay(attempt), clock, token);
        }
    }

    private TimeSpan RetryDelay(int attempt)
    {
        var ticks = Math.ScaleB(options.PublicationRetryInitialDelay.Ticks, attempt - 1);
        return ticks < options.PublicationRetryMaximumDelay.Ticks ? TimeSpan.FromTicks((long)ticks) : options.PublicationRetryMaximumDelay;
    }

    private async Task SetProgressAsync(ResourceScopeRef scope, string runId, string stepName, string state,
        int attempt, string? code, string? message, CancellationToken token)
    {
        for (var retry = 0; ; retry++)
        {
            var stored = await runs.GetRunExactAsync(scope, runId, token) ?? throw new FlowRunNotFoundException(runId);
            if (stored.Value.Status.IsTerminal()) throw new OperationCanceledException(token);
            var progress = new FlowOperationProgress(state, attempt, clock.GetUtcNow(), code) { ErrorMessage = message };
            try
            {
                await runs.UpdateRunAsync(stored.Value with
                {
                    Steps = stored.Value.Steps.Select(value => value.StepName == stepName
                    ? value with { OperationProgress = progress } : value).ToArray()
                }, stored.ETag, token);
                var progressEvent = await runs.AppendRunEventAsync(new(scope, runId, 0, FlowRunEventType.StepProgressChanged,
                    stepName, JsonSerializer.SerializeToElement(progress), progress.UpdatedAt), token);
                await events.PublishAsync(progressEvent, token);
                return;
            }
            catch (FlowConcurrencyException) when (retry < 20) { }
        }
    }
}
