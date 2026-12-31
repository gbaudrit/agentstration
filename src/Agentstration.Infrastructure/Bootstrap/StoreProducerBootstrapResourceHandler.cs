using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class StoreProducerBootstrapResourceHandler(StoreProducerRegistry producers, IResourceStore resources)
    : IBootstrapResourceHandler
{
    internal const string ResourceKind = "StoreProducerBinding";
    public string Kind => ResourceKind;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var (owner, store, producer, declaration) = Read(resource, operation);
        if (planning.Contains(Kind, owner.Name, owner.Namespace.Value)
            || planning.Contains(Kind + ":EntitySet", declaration.EntitySet, store.ToString()))
            throw Invalid("overlap");

        var resolved = await ResolveAsync(store, producer, declaration, planning, ct);
        planning.Register(Kind + ":EntitySet", declaration.EntitySet, store.ToString());
        if (resolved is null)
            return new(BootstrapResourceDisposition.Create, [new(Kind, owner.Name, BootstrapResourceDisposition.Create,
                "bootstrap_resource_dependency_pending")]);
        var (target, input) = resolved.Value;
        var id = BindingId(owner, target.Value.Uid);
        var previous = target.Value.Producers.SingleOrDefault(item => item.Uid == id);
        if (previous is not null && previous.Configuration != input) throw Invalid("configuration_changed");
        await producers.PreviewConfigurationAsync(target.Value, id, input, ct);
        return new(previous is null ? BootstrapResourceDisposition.Create : BootstrapResourceDisposition.Skip);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var (owner, store, producer, declaration) = Read(resource, operation);
        var (target, input) = await ResolveAsync(store, producer, declaration, null, ct) ?? throw Invalid("dependency_missing");
        var id = BindingId(owner, target.Value.Uid);
        if (target.Value.Producers.SingleOrDefault(item => item.Uid == id) is { } previous)
        {
            if (previous.Configuration != input) return BootstrapResourceApplyResult.Conflict;
            await producers.PreviewConfigurationAsync(target.Value, id, input, ct);
            return BootstrapResourceApplyResult.Skipped;
        }
        await producers.ConfigureAsync(store, id, input, target.ETag, ct);
        return BootstrapResourceApplyResult.Created;
    }

    internal ScopedResourceAddress StoreAddress(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation) =>
        Read(resource, operation).Store;

    internal async Task<(StoredResource<StoreResource> Store, StoreProducerBindingInput Input)> ReadApprovedAsync(
        BootstrapResourceDocument resource, BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        var (_, store, producer, declaration) = Read(resource, operation);
        return await ResolveAsync(store, producer, declaration, null, cancellationToken) ?? throw Invalid("dependency_missing");
    }

    internal Task<StoredResource<StoreResource>> ApplyApprovedAsync(ScopedResourceAddress address, Guid bindingUid,
        StoreProducerBindingInput input, string expectedETag, CancellationToken cancellationToken) =>
        producers.ConfigureAsync(address, bindingUid, input, expectedETag, cancellationToken);

    private async Task<(StoredResource<StoreResource>, StoreProducerBindingInput)?> ResolveAsync(ScopedResourceAddress store,
        ScopedResourceAddress producer, Declaration declaration, BootstrapPlanningContext? planned, CancellationToken ct)
    {
        var owner = store.ScopeRef;
        var target = await resources.GetExactAsync<StoreResource>(store, ct);
        var dependency = await ReadProducerAsync(producer, ct);
        if (dependency is { } exact)
        {
            if (!exact.Enabled || exact.Design is not { Materialization: not null } design || design.Destination.Address != store)
                throw Invalid("destination_mismatch");
            await producers.RequireProducerAsync(exact.Producer, owner, ct);
        }
        else
        {
            if (!TryPlanned(producer, out var document)
                || DataSourceMaterializationBootstrapBinding.Read(document) is not { } mapping
                || mapping.Store.Address(StoreResourceKinds.Store, producer.ScopeRef, producer.Namespace) != store
                || mapping.ModelVersion != declaration.ModelVersion)
                throw Invalid("destination_mismatch");
            if (document.Definition.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
                throw Invalid("producer_disabled");
            var mappingAddress = mapping.Materialization.Address(producer.ScopeRef, producer.Namespace);
            var published = (await resources.GetExactAsync<DataMaterializationResource>(mappingAddress, ct))?.Value.Versions
                .SingleOrDefault(item => item.Version == mapping.Materialization.Version);
            var entitySet = published?.Mapping.TargetEntitySet
                ?? DataMaterializationBootstrapResourceHandler.PlannedTarget(planned, mappingAddress, mapping.Materialization.Version, owner)?.EntitySet;
            if (entitySet != declaration.EntitySet) throw Invalid("entity_set_unavailable");
        }

        if (target is null || target.Value.ModelRevisions.LastOrDefault() is not { } latest)
        {
            if (!TryPlanned(store, out var document) || !document.Definition.TryGetProperty("modelVersion", out var model)
                || model.GetString() != declaration.ModelVersion)
                throw Invalid("model_unavailable");
            return null;
        }
        var set = latest.EntitySets.SingleOrDefault(item => item.Name == declaration.EntitySet);
        if (latest.Version != declaration.ModelVersion || set is null)
            throw Invalid("entity_set_unavailable");
        if (dependency is null)
        {
            if (target.Value.Producers.Any(item => StoreProducerPolicy.Overlaps(item.Configuration.Scope, new(set.Uid))))
                throw Invalid("overlap");
            return null;
        }

        var resolved = dependency.Value;
        if (resolved.Design!.Destination.Uid != target.Value.Uid || resolved.Design.Destination.ModelRevisionUid != latest.Uid
            || resolved.Design.EntitySetUid != set.Uid)
            throw Invalid("destination_mismatch");
        return (target, new(resolved.Producer, new(set.Uid), declaration.Freshness, resolved.Design.Materialization));

        bool TryPlanned(ScopedResourceAddress address, out BootstrapResourceDocument document)
        {
            document = null!;
            return planned is not null && address.ScopeRef == owner
                && planned.TryGetDocument(address.Kind, address.Name, address.Namespace.Value, out document);
        }
    }

    private async Task<(StoreProducerReference Producer, bool Enabled, StructuredIngestionDesign? Design)?> ReadProducerAsync(
        ScopedResourceAddress address, CancellationToken ct)
    {
        if (address.Kind == DataSourceResourceKinds.DataSource)
        {
            var source = (await resources.GetExactAsync<DataSourceResource>(address, ct))?.Value;
            return source is null ? null : (new(address, source.Uid, source.Generation), source.Definition.Enabled, source.Definition.Dataset?.Structured);
        }
        var projection = (await resources.GetExactAsync<ProjectionResource>(address, ct))?.Value;
        return projection is null ? null : (new(address, projection.Uid, projection.Generation), projection.Definition.Enabled, projection.Definition.StructuredOutput);
    }

    private (ScopedResourceAddress Owner, ScopedResourceAddress Store, ScopedResourceAddress Producer, Declaration Definition) Read(
        BootstrapResourceDocument resource, BootstrapResourceOperationContext operation)
    {
        var owner = new ScopedResourceAddress(DataSourceProfileBootstrapResourceHandler.TargetScope(operation),
            resource.Metadata.Namespace, Kind, resource.Metadata.Name);
        var definition = ResourceManifestSerializer.FromJson<Declaration>(resource.Definition.GetRawText());
        if (definition is not { Store: not null, Producer.Kind: DataSourceResourceKinds.DataSource or ProjectionKinds.Projection }
            || string.IsNullOrWhiteSpace(definition.EntitySet) || string.IsNullOrWhiteSpace(definition.ModelVersion))
            throw Invalid("definition_invalid");
        StoreProducerRegistry.ValidateFreshness(definition.Freshness);
        var store = definition.Store.Address(StoreResourceKinds.Store, owner.ScopeRef, owner.Namespace);
        if (store.ScopeRef != owner.ScopeRef) throw Invalid("store_scope_invalid");
        return (owner, store, new(definition.Producer.ScopeRef ?? owner.ScopeRef, definition.Producer.Namespace ?? owner.Namespace,
            definition.Producer.Kind, definition.Producer.Name), definition);
    }

    internal static Guid BindingId(ScopedResourceAddress declaration, Guid storeUid) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{storeUid:D}/{declaration.Namespace.Value}/{declaration.Name}")).AsSpan(0, 16));

    private static InvalidOperationException Invalid(string code) => new($"bootstrap_store_producer_{code}");

    private sealed record Declaration(BootstrapResourceName Store, ProducerName Producer, string ModelVersion, string EntitySet,
        StoreProducerFreshnessPolicy Freshness);
    private sealed record ProducerName(string Kind, string Name, ResourceNamespace? Namespace = null, ResourceScopeRef? ScopeRef = null);
}
