using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StoreProducerExecution(IResourceStore resources, DataSourceManagementService sources,
    DataSourceAcquisitionService acquisitions, ProjectionManagementService definitions, KnowledgeProjectionService projections,
    TimeProvider clock, IResourceLifecycleStore lifecycle)
    : IStoreProducerExecution
{
    public async Task<IReadOnlyList<StoreProducerCandidate>> ListCandidatesAsync(StoreResource store, CancellationToken ct)
    {
        var owner = store.ScopeRef!.Value;
        var result = new List<StoreProducerCandidate>();
        await CollectAsync(DataSourceResourceKinds.DataSource, (DataSourceResource item) =>
            (item.Definition.DisplayName, item.Definition.Enabled, item.Definition.Dataset?.Structured));
        await CollectAsync(ProjectionKinds.Projection, (ProjectionResource item) =>
            (item.Definition.DisplayName, item.Definition.Enabled, item.Definition.StructuredOutput));
        return result.OrderBy(item => item.DisplayName, StringComparer.Ordinal).ToArray();

        async Task CollectAsync<T>(string kind, Func<T, (string Label, bool Enabled, StructuredIngestionDesign? Design)> examine)
            where T : Resource
        {
            const int pageSize = 100;
            for (var skip = 0; ; skip += pageSize)
            {
                var page = await resources.ListVisibleAsync<T>(owner, kind, skip, pageSize, ct);
                foreach (var entry in await lifecycle.FilterListedAsync(page, ct))
                {
                    var item = entry.Value;
                    var (label, enabled, design) = examine(item);
                    if (!enabled || design is null || design.Destination.Uid != store.Uid || item.ScopeRef is not { } scope) continue;
                    var exact = new StoreProducerReference(new(scope, item.Namespace, kind, item.Name), item.Uid, item.Generation);
                    result.Add(new(exact, label, new(design.Materialization is not null ? design.EntitySetUid : null), design.Materialization));
                }
                if (page.Count < pageSize) return;
            }
        }
    }

    public async Task ValidateDestinationAsync(StoreResource store, StoreProducerBindingInput input, CancellationToken ct)
    {
        var producer = input.Producer;
        var address = producer.Address;
        try
        {
            if (address.Kind == DataSourceResourceKinds.DataSource)
            {
                var source = await sources.ResolveForUseAsync(address.Namespace, address.Name, address.ScopeRef, store.ScopeRef!.Value, ct);
                Verify(source.Value, producer, source.Value.Definition.Dataset?.Structured, store, input);
                return;
            }
            var definition = (await definitions.GetAsync(address, ct)).Value;
            Verify(definition, producer, definition.Definition.StructuredOutput, store, input);
        }
        catch (Exception exception) when (exception is DataSourceValidationException or KnowledgeProjectionException)
        { throw new StoreProducerException("producer-destination-unavailable"); }
    }

    public async Task<StoreProducerPublication> RefreshAsync(StoreResource store, StoreProducerBinding binding, Guid refreshUid,
        Func<string, CancellationToken, Task>? onExecutionStarted, CancellationToken ct)
    {
        var key = "store-refresh-" + refreshUid.ToString("N");
        var producer = binding.Configuration.Producer;
        var address = producer.Address;
        var owner = store.ScopeRef!.Value;
        if (address.Kind == DataSourceResourceKinds.DataSource)
        {
            try
            {
                var source = await sources.ResolveForUseAsync(address.Namespace, address.Name, address.ScopeRef, owner, ct);
                Verify(source.Value, producer, source.Value.Definition.Dataset?.Structured, store, binding.Configuration);
                var started = await acquisitions.StartAsync(address.Namespace, address.Name, address.ScopeRef,
                    JsonSerializer.SerializeToElement(new { }), key, key, null, ct);
                var value = started.Value;
                if (onExecutionStarted is not null && value.IdempotencyKey == key)
                    await onExecutionStarted(value.FlowRunId, ct);
                while (value.State is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running || value.ProducerPublicationPending)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250), clock, ct);
                    value = (await acquisitions.GetAsync(value.Namespace, value.Name, ct)).Value;
                }
                if (value.State != DataSourceAcquisitionState.Succeeded || value.Manifest is null || value.Publication?.Store is null)
                    throw new StoreProducerException("acquisition-failed");
                return await CurrentPublicationAsync(value.Dataset?.StructuredIngestion, store, binding, ct);
            }
            catch (Exception exception) when (exception is DataSourceValidationException or DataSourceAcquisitionException)
            { throw new StoreProducerException("acquisition-unavailable"); }
        }

        try
        {
            var definition = (await definitions.GetAsync(address, ct)).Value;
            Verify(definition, producer, definition.Definition.StructuredOutput, store, binding.Configuration);
            var started = await projections.AdmitProjectionAsync(ProjectionManagementService.Reference(definition),
                new() { IdempotencyKey = key, Parameters = definition.Definition.ProjectionParameters }, ct);
            var value = started.Value;
            if (onExecutionStarted is not null && value.IdempotencyKey == key)
                await onExecutionStarted(value.OrchestrationFlowRunId ?? value.ProjectionFlowRunId, ct);
            while (value.State == KnowledgeProjectionState.Running || value.ProducerPublicationPending)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), clock, ct);
                value = (await projections.GetAsync(value.Name, value.Namespace, ct)).Value;
            }
            if (value.State != KnowledgeProjectionState.Succeeded || value.SnapshotName is null || value.OutputLifecycleState is not null)
                throw new StoreProducerException("projection-failed");
            return await CurrentPublicationAsync(value.StructuredOutput, store, binding, ct);
        }
        catch (KnowledgeProjectionException) { throw new StoreProducerException("projection-unavailable"); }
    }

    private static void Verify(Resource resource, StoreProducerReference producer, StructuredIngestionDesign? destination,
        StoreResource store, StoreProducerBindingInput binding)
    {
        if (resource.Uid != producer.Uid || resource.Generation != producer.Generation || destination is null
            || destination.Destination.Uid != store.Uid || destination.Destination.Address != new ScopedResourceAddress(
                store.ScopeRef!.Value, store.Namespace, store.Kind, store.Name)
            || binding.Scope.EntitySetUid is { } entitySet && destination.EntitySetUid != entitySet
            || destination.Materialization != binding.Materialization)
            throw new StoreProducerException("producer-destination-changed");
    }

    // Refresh observes the same committed receipt as a direct run. Another completed
    // acquisition or Projection with newer input may already own the head.
    private async Task<StoreProducerPublication> CurrentPublicationAsync(AcceptedStructuredIngestion? plan,
        StoreResource store, StoreProducerBinding binding, CancellationToken ct)
    {
        if (plan is null || plan.ProducerRevision != binding.Configuration.Producer
            || plan.Destination.Uid != store.Uid || plan.Destination.Address != new ScopedResourceAddress(
                store.ScopeRef!.Value, store.Namespace, store.Kind, store.Name)
            || binding.Configuration.Scope.EntitySetUid is { } entitySet && plan.EntitySetUid != entitySet)
            throw new StoreProducerException("publication-outside-destination");
        var current = (await resources.GetExactAsync<StoreResource>(plan.Destination.Address, ct))?.Value;
        var active = current?.Producers.SingleOrDefault(item => item.Uid == binding.Uid);
        if (current?.Uid != store.Uid || active?.Configuration != binding.Configuration
            || active.Publication is not { } publication)
            throw new StoreProducerException("publication-unavailable");
        return publication;
    }
}
