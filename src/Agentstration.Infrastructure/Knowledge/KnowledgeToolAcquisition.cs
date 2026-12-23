using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows.Application;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Stores;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Knowledge;

internal sealed class KnowledgeToolAcquisition(DataSourceManagementService sources, DataSourceAcquisitionService acquisitions,
    IResourceStore resources, ICurrentRequestContext request, IRequestContextScopeFactory scopes, IAuthorizationService authorization,
    IEnumerable<IToolExecutionEventSink> events, DataSourceContentOptions options, TimeProvider clock,
    Agentstration.Infrastructure.Runtime.ExecutionCausalEvidenceRecorder usageEvidence) : IRuntimeKnowledgeToolAcquisition
{
    public async Task PrepareAsync(ToolExecutionContext context, CancellationToken ct)
    {
        if (context.KnowledgeDataSource is not { } target || context.InvocationOwner is not { } owner
            || context.BoundConsumerScope != target.Address.ScopeRef
            || request.Current.VerifiedOrigin is not { IsValid: true })
            throw Failure("knowledge_acquisition_not_authorized", "The Knowledge Tool cannot acquire data in this execution scope.");
        if (target.Operation == "query" && UsesRetainedQuerySelection(context.Arguments))
        {
            await usageEvidence.RecordPreparationAsync(context, ExecutionCausalEvidenceKind.ReusedPreparation, null, ct);
            return;
        }

        var caller = request.Current;
        await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsRead, ct);
        try
        {
            var source = await ResolveAsync(target, ct);
            var producer = await ProducerAsync(source, ct);
            var deadline = clock.GetUtcNow() + options.DirectQueryTimeout;
            var key = "knowledge-tool-" + Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{owner.AssignmentId:D}:{owner.ToolCallId:D}")));
            var history = await HistoryAsync(source, caller, ct);
            if (history.FirstOrDefault(item => IsFresh(item, source, producer)) is { } fresh)
            {
                await RecordPreparationAsync(context, fresh, key, caller, ExecutionCausalEvidenceKind.ReusedPreparation, ct);
                return;
            }
            if (producer is { RefreshOnDemand: false })
                throw Failure("knowledge_acquisition_disabled", "The Data Source producer does not allow on-demand acquisition.");
            await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, ct);

            using var activity = FlowRunService.ActivitySource.StartActivity("knowledge.tool.acquisition", ActivityKind.Internal);
            activity?.SetTag("agentstration.run.id", context.RunId);
            activity?.SetTag("agentstration.tool.call_id", context.ToolCallId);
            activity?.SetTag("agentstration.data_source.uid", source.Uid.ToString("D"));
            DataSourceAcquisitionResource started;
            try
            {
                started = history.FirstOrDefault(item => CanJoin(item, caller))
                    ?? (await acquisitions.StartKnowledgeToolAcquisitionAsync(source, key, key, ct)).Value;
            }
            catch (DataSourceAcquisitionException error) when (error.Code == "data_source_acquisition_already_running")
            {
                history = await HistoryAsync(source, caller, ct);
                if (history.FirstOrDefault(item => IsFresh(item, source, producer)) is { } concurrentPublication)
                {
                    await RecordPreparationAsync(context, concurrentPublication, key, caller, ExecutionCausalEvidenceKind.SharedPreparation, ct);
                    return;
                }
                started = history.FirstOrDefault(item => CanJoin(item, caller)) ?? throw Failure(
                    "knowledge_acquisition_unavailable", "A concurrent Data Source acquisition could not be resolved. Retry the Tool to read its publication.");
            }
            activity?.SetTag("agentstration.data_source.acquisition_id", started.Name);
            activity?.SetTag("agentstration.flow.run_id", started.FlowRunId);
            await RecordPreparationAsync(context, started, key, caller, ExecutionCausalEvidenceKind.SharedPreparation, ct);
            foreach (var sink in events)
                await sink.PublishAsync(new ToolExecutionAcquisitionStarted(context, clock.GetUtcNow(), started.Name, started.FlowRunId), ct);
            await AwaitPublicationAsync(started, deadline, ct);
            _ = await ResolveAsync(target, ct);
        }
        catch (Exception exception) when (exception is DataSourceAcquisitionException or DataSourceValidationException or StoreException)
        {
            throw Failure("knowledge_acquisition_failed", "The Data Source acquisition required by this Knowledge Tool could not complete.");
        }
    }

    private Task RecordPreparationAsync(ToolExecutionContext context, DataSourceAcquisitionResource acquisition, string key,
        RequestContext caller, ExecutionCausalEvidenceKind otherOwner, CancellationToken token)
    {
        var owned = acquisition.IdempotencyKey == key && acquisition.CreatedBy == caller.PrincipalId
            && acquisition.ScopeRef == context.ScopeRef
            && ExecutionOriginEvidence.SameInvocation(acquisition.VerifiedOrigin, caller.VerifiedOrigin);
        return usageEvidence.RecordPreparationAsync(context,
            owned ? ExecutionCausalEvidenceKind.AttributedPreparation : otherOwner, acquisition.FlowRunId, token);
    }

    private async Task<DataSourceResource> ResolveAsync(RuntimeKnowledgeDataSource target, CancellationToken ct)
    {
        var address = target.Address;
        var source = (await sources.ResolveForUseAsync(address.Namespace, address.Name, address.ScopeRef, address.ScopeRef, ct)).Value;
        if (source.Uid != target.Uid || source.Generation != target.Generation || !source.Definition.Enabled
            || source.Definition.Dataset is not { Retained: true })
            throw Failure("knowledge_acquisition_source_changed", "The admitted Data Source revision is unavailable for this Knowledge Tool.");
        return source;
    }

    private async Task<StoreProducerFreshnessPolicy?> ProducerAsync(DataSourceResource source, CancellationToken ct)
    {
        if (source.Definition.Dataset?.Structured is not { } design) return null;
        var store = (await resources.GetExactAsync<StoreResource>(design.Destination.Address, ct))?.Value;
        if (store?.Uid != design.Destination.Uid)
            throw Failure("knowledge_acquisition_destination_unavailable", "The Data Source destination is unavailable for this Knowledge Tool.");
        var address = new ScopedResourceAddress(source.ScopeRef!.Value, source.Namespace, source.Kind, source.Name);
        var binding = StoreProducerRegistry.DemandWrite(store, address, design.EntitySetUid, design.Materialization);
        return binding is { AutomaticallyReserved: false } ? binding.Configuration.Freshness : null;
    }

    private async Task<DataSourceAcquisitionResource[]> HistoryAsync(DataSourceResource source, RequestContext caller, CancellationToken ct)
    {
        using var operational = scopes.Push(caller);
        var records = await resources.ListExactAsync<DataSourceAcquisitionResource>(ResourceScopeRef.Workspace(caller.WorkspaceId),
            DataSourceResourceKinds.DataSourceAcquisition, 0, 10001, ct);
        if (records.Count > Math.Min(options.DocumentQueryMaximumInventory, 10000))
            throw Failure("knowledge_acquisition_inventory_limit", "The Data Source acquisition history exceeds the supported limit.");
        return records.Select(item => item.Value).Where(item => item.TenantId == caller.TenantId && item.WorkspaceId == caller.WorkspaceId
            && item.DataSourceUid == source.Uid && item.DataSourceGeneration == source.Generation
            && item.DataSourceScopeRef == source.ScopeRef && item.DataSourceNamespace == source.Namespace && item.LogicalScopeRef == source.ScopeRef)
            .OrderByDescending(item => item.CreatedAt).ToArray();
    }

    private bool IsFresh(DataSourceAcquisitionResource item, DataSourceResource source, StoreProducerFreshnessPolicy? producer)
    {
        if (!Retained(item) || item.CompletedAt is not { } completed) return false;
        var now = clock.GetUtcNow();
        return source.Definition.Dataset?.Lifecycle?.IsExpired(completed, now) != true
            && (producer is null || now - completed <= producer.MaximumAge);
    }

    private async Task AwaitPublicationAsync(DataSourceAcquisitionResource acquisition, DateTimeOffset deadline, CancellationToken ct)
    {
        while (IsActive(acquisition.State))
        {
            if (clock.GetUtcNow() >= deadline)
                throw Failure("knowledge_acquisition_timed_out", "The Data Source acquisition did not complete in time for this Knowledge Tool.");
            await Task.Delay(options.DirectQueryPollInterval, clock, ct);
            acquisition = (await acquisitions.GetAsync(acquisition.Namespace, acquisition.Name, ct)).Value;
        }
        if (!Retained(acquisition))
            throw Failure("knowledge_acquisition_failed", "The Data Source acquisition did not produce retained data for this Knowledge Tool.");
    }

    private static bool IsActive(DataSourceAcquisitionState state) =>
        state is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running or DataSourceAcquisitionState.WaitingForChild;

    private static bool CanJoin(DataSourceAcquisitionResource item, RequestContext caller) => IsActive(item.State)
        && item.CreatedBy == caller.PrincipalId && ExecutionOriginEvidence.SameInvocation(item.VerifiedOrigin, caller.VerifiedOrigin);

    private static bool UsesRetainedQuerySelection(JsonElement? arguments) => arguments is { ValueKind: JsonValueKind.Object } input
        && input.TryGetProperty("request", out var selection) && selection.ValueKind == JsonValueKind.Object
        && (selection.TryGetProperty("cursor", out var cursor) && cursor.ValueKind == JsonValueKind.String
            || selection.TryGetProperty("acquisitionId", out var acquisition) && acquisition.ValueKind == JsonValueKind.String);

    private static bool Retained(DataSourceAcquisitionResource acquisition) => acquisition.State == DataSourceAcquisitionState.Succeeded
        && acquisition.Content is not null && acquisition.ContentRetiringAt is null && acquisition.ContentRetiredAt is null;

    private static ToolDefinitionInvocationException Failure(string code, string message) => new(code, message) { IsPublicDiagnostic = true };
}
