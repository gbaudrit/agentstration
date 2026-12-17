using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class DataSourceQueryExposureBootstrapHandler(
    DataSourceManagementService sources, DataSourceQueryService queries, DataSourceQueryToolService tools,
    IResourceStore resources, IOperationalTopologyProvisioner topology, IRequestContextScopeFactory scopes) : IBootstrapResourceHandler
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
        if (await IsExposedAsync(source, scope, ct)) return BootstrapResourceApplyResult.Skipped;

        if (operation.ActorPrincipalId is not { } actor)
            throw new InvalidOperationException("bootstrap_data_source_query_actor_required");
        var workspace = operation.ProfileScope == BootstrapProfileScope.Instance
            ? await topology.GetInstanceOperationsWorkspaceAsync(ct)
            : operation.ProfileScope == BootstrapProfileScope.Tenant
                ? await topology.GetTenantOperationsWorkspaceAsync(operation.Target!.TenantId!.Value, ct) : null;
        var context = new RequestContext(actor, workspace?.TenantId ?? operation.Target!.TenantId!.Value,
            workspace?.Id ?? operation.Target!.WorkspaceId!.Value);
        using var execution = operation.ProfileScope == BootstrapProfileScope.Instance ? scopes.PushInstance(context)
            : operation.ProfileScope == BootstrapProfileScope.Tenant ? scopes.PushTenantAdministration(context) : scopes.Push(context);

        var query = await queries.EnsureDefaultAsync(scope, new(name, scope, ns), source.Uid, ct)
            ?? throw new InvalidOperationException("bootstrap_data_source_query_unavailable");
        var versions = await queries.VersionsAsync(scope, ns, query.Name, ct);
        var latest = versions.FirstOrDefault() ?? throw new InvalidOperationException("bootstrap_data_source_query_unavailable");
        var exposure = await tools.SetExposureAsync(query, true, latest.Version, ct);
        if (!exposure.Enabled || exposure.Tool is null)
            throw new InvalidOperationException("bootstrap_data_source_query_exposure_unavailable");
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<bool> IsExposedAsync(DataSourceResource source, ResourceScopeRef scope, CancellationToken ct)
    {
        var name = DataSourceQueryService.DefaultName(source.Uid);
        var query = await resources.GetExactAsync<DataSourceQueryResource>(
            new(scope, source.Namespace, DataSourceResourceKinds.DataSourceQuery, name), ct);
        return query is not null
            && await tools.ExposureAsync(query.Value, ct) is { Enabled: true, Tool: { } tool }
            && await tools.IsInPublishedToolSetAsync(scope, source.Namespace, source.Uid, tool, ct);
    }

    private static void EnsureQueryable(DataSourceResource source)
    {
        if (!source.Definition.Enabled || source.Definition.Dataset is not ({ Structured: not null } or { Retained: false, Lifecycle.AllowDirect: true }))
            throw new InvalidOperationException("bootstrap_data_source_query_unavailable");
    }
}
