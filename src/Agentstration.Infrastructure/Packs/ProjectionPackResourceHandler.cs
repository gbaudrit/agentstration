using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Infrastructure.Flows;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Packs;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Packs;

internal sealed class ProjectionPackResourceHandler(ProjectionManagementService projections, IResourceStore resources,
    IResourceScopeOperations scopes, IKnowledgeFlowResolver flows, IKnowledgeProjectionInputResolver inputs) : IPackResourceHandler
{
    public string Kind => ProjectionKinds.Projection;
    public int InstallOrder => 55; // Data Sources in this Pack must be installed first.

    public async Task ValidateAsync(PackResourceDocument resource, PackResourcePlan plan, CancellationToken ct)
    {
        try { await ValidateDependenciesAsync(resource, plan, ct); }
        catch (KnowledgeSourceValidationException error) { throw new PackValidationException(error.Code, error.Message); }
        catch (KnowledgeProjectionException error) { throw new PackValidationException(error.Code, error.Message); }
    }

    private async Task ValidateDependenciesAsync(PackResourceDocument resource, PackResourcePlan plan, CancellationToken ct)
    {
        var definition = Read(resource);
        var address = Address(plan.Namespace, resource.Name);
        ProjectionManagementService.ValidateStructure(address, definition);
        await ValidateFlowAsync(definition.ProjectionFlow ?? throw Invalid(), KnowledgeFlowContracts.Projection);
        if (definition.RetrievalFlow is { } retrieval)
            await ValidateFlowAsync(retrieval, KnowledgeFlowContracts.Retrieval);
        var hasStoreInput = false;
        var pending = false;
        var allowDirectResult = ProjectionCompositionService.AllowsDirectResult(definition);
        foreach (var binding in definition.DataSources)
        {
            if (binding.TransformationFlow is { } transformation)
                await ValidateFlowAsync(transformation, KnowledgeFlowContracts.ArtifactTransformation);
            var source = binding.DataSource;
            if (source.ScopeRef is null && plan.Bindings.Any(item => !item.IsResolved
                && item.TargetKind == PackBindingTargetKind.DataSource && source.Name == $"binding-{item.Name}"))
            {
                pending = true;
                continue;
            }

            var planned = Planned(DataSourceResourceKinds.DataSource, source.Name, source.ScopeRef, source.Namespace);
            if (planned is not null)
            {
                var dataset = DataSourcePackResourceHandler.Parse(planned).Definition.Dataset;
                KnowledgeInputFreshness.ValidateFallback(binding, dataset);
                if (dataset is not null)
                    ProjectionCompositionService.ValidateNativeInput(definition, allowDirectResult, dataset.Structured?.Destination is not null);
                hasStoreInput |= dataset?.Structured?.Destination is not null;
            }
            else
            {
                var resolved = await inputs.ResolveDependencyAsync(address.ScopeRef, plan.Namespace, binding, ct);
                if (resolved.DatasetDependencyHash is not null)
                    ProjectionCompositionService.ValidateNativeInput(definition, allowDirectResult, resolved.Store is not null);
                hasStoreInput |= resolved.Store is not null;
            }
        }
        if (!pending)
            ProjectionCompositionService.ValidateLifecycle(definition, hasStoreInput);

        PackResourceDocument? Planned(string kind, string name, ResourceScopeRef? scope, ResourceNamespace? ns) =>
            (scope ?? address.ScopeRef) == address.ScopeRef && (ns ?? plan.Namespace) == plan.Namespace
                ? plan.Resources.SingleOrDefault(item => item.Kind == kind && item.Name == name)
                : null;

        async Task ValidateFlowAsync(KnowledgeFlowTarget target, string contract)
        {
            var planned = Planned(FlowResourceKinds.Flow, target.Name, target.ScopeRef, target.Namespace);
            if (planned is not null)
            {
                var flow = FlowPackResourceHandler.Parse(planned).Definition;
                if (!flow.Publish || (target.UseActiveVersion ? !flow.Activate : flow.Version != target.Version)
                    || flow.Metadata.GetValueOrDefault(FlowMetadataKeys.Contract) != contract)
                    throw Invalid();
                return;
            }

            var resolved = await flows.ResolveAsync(address.ScopeRef, plan.Namespace, target, ct);
            if (resolved.Contract != contract) throw Invalid();
            await flows.ValidatePinnedAsync(resolved, ct);
        }
    }

    public async Task<bool> ExistsAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        await resources.GetExactAsync<ProjectionResource>(Address(ns, name), ct) is not null;

    public async Task<ManagedPackResource> InstallAsync(PackResourceDocument resource, PackIdentity pack, ResourceNamespace ns,
        string version, CancellationToken ct)
    {
        var address = Address(ns, resource.Name);
        var metadata = ResourceManifestSerializer.FromJson<ResourceMetadata>(resource.Manifest.GetProperty("metadata").GetRawText());
        var saved = await projections.CreateAsync(new(resource.Name, Read(resource), address.ScopeRef, ns),
            PackProvenance.Add(metadata, pack, ns, version), ct);
        return Managed(resource, ns, saved.ETag);
    }

    public async Task<ManagedPackResource> UpdateAsync(PackResourceDocument resource, ManagedPackResource current, PackIdentity pack,
        string version, CancellationToken ct)
    {
        var saved = await projections.UpdateAsync(Address(current.Namespace, resource.Name), Read(resource), current.VersionToken, ct);
        return Managed(resource, current.Namespace, saved.ETag);
    }

    public async Task<string?> GetVersionTokenAsync(ResourceNamespace ns, string name, CancellationToken ct) =>
        (await resources.GetExactAsync<ProjectionResource>(Address(ns, name), ct))?.ETag;

    public Task DeleteAsync(ManagedPackResource resource, PackRemovalOptions options, CancellationToken ct) =>
        projections.DeleteAsync(Address(resource.Namespace, resource.Name), resource.VersionToken, ct);

    private static ManagedPackResource Managed(PackResourceDocument resource, ResourceNamespace ns, string etag) =>
        new() { Name = resource.Name, Namespace = ns, Kind = resource.Kind, Path = resource.Path, VersionToken = etag };

    internal static bool IsPortable(ProjectionDefinition definition) =>
        definition is { Output: null, StructuredOutput: null, Orchestration: null, Transformations.Count: 0, Compositions.Count: 0 }
        && definition.DataSources is not null
        && definition.DataSources.All(source => source is { DataSource: not null, AcquisitionTarget: null, Transformations.Count: 0 });

    private static ProjectionDefinition Read(PackResourceDocument resource)
    {
        if (resource.Manifest.TryGetProperty("definition", out var raw)
            && raw.Deserialize<ProjectionDefinition>(JsonSerializerOptions.Web) is { } definition && IsPortable(definition))
            return definition;
        throw Invalid();
    }

    private static PackValidationException Invalid() =>
        new("pack_projection_invalid", "Choose a portable direct-result Projection with compatible Data Source and published Flow dependencies.");

    private ScopedResourceAddress Address(ResourceNamespace ns, string name) => new(scopes.DefaultScopeRef(Kind), ns, Kind, name);
}
