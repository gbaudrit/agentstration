using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class DataSourceQueryExposureBootstrapHandler(
    DataSourceManagementService sources, DataSourceQueryService queries, DataSourceQueryToolService tools,
    IResourceStore resources, IOperationalTopologyProvisioner topology, IRequestContextScopeFactory scopes) : IBootstrapResourceHandler, IBootstrapDerivedEffect
{
    internal const string ResourceKind = "DataSourceQueryExposure";
    public string Kind => ResourceKind;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var ns = resource.Metadata.Namespace;
        var name = resource.Metadata.Name;
        var source = await sources.GetAsync(ns, name, scope, ct);
        if (source is null)
        {
            if (!WorkspaceBootstrapResource.IsAvailable(planning, DataSourceResourceKinds.DataSource, name, ns))
                throw new InvalidOperationException($"Referenced DataSource '{ns}/{name}' does not exist and was not planned earlier.");
        }
        else
        {
            EnsureQueryable(source.Value);
            if (await IsExposedAsync(source.Value, scope, ct))
                return new(BootstrapResourceDisposition.Skip);
        }
        return WorkspaceBootstrapResource.Created(planning, Kind, name, ns, resource);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var ns = resource.Metadata.Namespace;
        var name = resource.Metadata.Name;
        var source = (await sources.GetAsync(ns, name, scope, ct))?.Value
            ?? throw new InvalidOperationException($"Referenced DataSource '{ns}/{name}' does not exist.");
        EnsureQueryable(source);
        if (await IsExposedAsync(source, scope, ct, exactPublication: operation.ApprovedActionKey is not null))
            return BootstrapResourceApplyResult.Skipped;

        if (operation.ActorPrincipalId is not { } actor)
            throw new InvalidOperationException("bootstrap_data_source_query_actor_required");
        var context = await BootstrapOperationalScope.ResolveAsync(operation, actor, topology, ct);
        using var execution = BootstrapOperationalScope.Push(scopes, operation.ProfileScope, context);

        var query = await queries.EnsureDefaultAsync(scope, new(name, scope, ns), source.Uid, ct)
            ?? throw new InvalidOperationException("bootstrap_data_source_query_unavailable");
        var versions = await queries.VersionsAsync(scope, ns, query.Name, ct);
        var latest = versions.FirstOrDefault() ?? throw new InvalidOperationException("bootstrap_data_source_query_unavailable");
        var exposure = await tools.SetExposureAsync(query, true, latest.Version, ct);
        if (!exposure.Enabled || exposure.Tool is null)
            throw new InvalidOperationException("bootstrap_data_source_query_exposure_unavailable");
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<bool> IsExposedAsync(DataSourceResource source, ResourceScopeRef scope, CancellationToken ct, bool exactPublication = false)
    {
        var name = DataSourceQueryService.DefaultName(source.Uid);
        var query = await resources.GetExactAsync<DataSourceQueryResource>(
            new(scope, source.Namespace, DataSourceResourceKinds.DataSourceQuery, name), ct);
        if (query is null) return false;
        if (exactPublication) return await tools.ReadPublishedExposureAsync(query.Value, ct) is not null;
        return await tools.ExposureAsync(query.Value, ct) is { Enabled: true, Tool: { } tool }
            && await tools.IsInPublishedToolSetAsync(scope, source.Namespace, source.Uid, tool, ct);
    }

    async Task<BootstrapDerivedEffectReceipt?> IBootstrapDerivedEffect.ObserveAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, string actionKey, bool retained, CancellationToken cancellationToken)
    {
        var query = await ReadApprovedDefaultQueryAsync(resource, operation, cancellationToken);
        if (query is null || await tools.ReadPublishedExposureAsync(query.Value, cancellationToken) is not { } exact)
            return null;
        var address = new ScopedResourceAddress(query.Value.ScopeRef!.Value, query.Value.Namespace, query.Value.Kind, query.Value.Name);
        var outputs = new List<BootstrapDerivedNativeRevision>
        {
            new(address, new(query.Value.Uid, query.Value.Generation, query.ETag, null))
        };
        outputs.AddRange(exact.Select(output => new BootstrapDerivedNativeRevision(
            new(output.ScopeRef, output.Namespace, output.Kind, output.Name), new(output.Uid, output.Generation, output.ETag, output.Version))));
        return new(Kind, actionKey, query.Value.Uid, null, outputs);
    }

    async Task<bool> IBootstrapDerivedEffect.CanContinueAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, string actionKey, CancellationToken cancellationToken) =>
        await ReadApprovedDefaultQueryAsync(resource, operation, cancellationToken) is not null;

    private async Task<StoredResource<DataSourceQueryResource>?> ReadApprovedDefaultQueryAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken cancellationToken)
    {
        var scope = DataSourceProfileBootstrapResourceHandler.TargetScope(operation);
        var ns = resource.Metadata.Namespace;
        var source = await sources.GetAsync(ns, resource.Metadata.Name, scope, cancellationToken);
        if (source is null) return null;
        EnsureQueryable(source.Value);
        var address = new ScopedResourceAddress(scope, ns, DataSourceResourceKinds.DataSourceQuery,
            DataSourceQueryService.DefaultName(source.Value.Uid));
        var query = await resources.GetExactAsync<DataSourceQueryResource>(address, cancellationToken);
        return query is { Value.Definition.Selection: var selection } && selection.SourceUid == source.Value.Uid
            && selection.Source.Name == source.Value.Name && selection.Source.ScopeRef == scope && selection.Source.Namespace == ns
            && selection.StorePublication is null
            ? query : null;
    }

    private static void EnsureQueryable(DataSourceResource source)
    {
        if (!source.Definition.Enabled || source.Definition.Dataset is not ({ Structured: not null } or { Retained: false, Lifecycle.AllowDirect: true }))
            throw new InvalidOperationException("bootstrap_data_source_query_unavailable");
    }
}
