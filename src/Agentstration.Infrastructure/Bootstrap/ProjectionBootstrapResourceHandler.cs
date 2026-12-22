using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Infrastructure.Declarative;
using Agentstration.Infrastructure.Flows;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Bootstrap;

internal sealed class ProjectionBootstrapResourceHandler(ProjectionManagementService projections, IResourceStore resources,
    IKnowledgeFlowResolver flows, IKnowledgeProjectionInputResolver inputs, DataSourceMaterializationBootstrapBinding materializations)
    : IBootstrapResourceHandler
{
    public string Kind => ProjectionKinds.Projection;
    public BootstrapProfileScope Scope => BootstrapProfileScope.Instance;
    public bool SupportsProfileScope(BootstrapProfileScope profileScope) => true;

    public async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var owner = Address(resource, operation);
        var definition = Read(resource);
        var materialization = DataSourceMaterializationBootstrapBinding.Read(resource);
        ProjectionManagementService.ValidateStructure(owner, definition);
        var pending = await CheckFlowAsync(owner, definition.ProjectionFlow, KnowledgeFlowContracts.Projection, planning, ct);
        if (definition.RetrievalFlow is { } retrieval)
            pending |= await CheckFlowAsync(owner, retrieval, KnowledgeFlowContracts.Retrieval, planning, ct);
        var hasStoreInput = false;
        var hasNativeInputWithoutStore = false;
        foreach (var binding in definition.DataSources)
        {
            if (binding.TransformationFlow is { } transformation)
                pending |= await CheckFlowAsync(owner, transformation, KnowledgeFlowContracts.ArtifactTransformation, planning, ct);
            var target = binding.DataSource;
            if ((target.ScopeRef ?? owner.ScopeRef) == owner.ScopeRef
                && planning.TryGetDocument(DataSourceResourceKinds.DataSource, target.Name, (target.Namespace ?? owner.Namespace).Value,
                    out var sourceDocument)
                && await resources.GetExactAsync<DataSourceResource>(new(owner.ScopeRef, target.Namespace ?? owner.Namespace,
                    DataSourceResourceKinds.DataSource, target.Name), ct) is null)
            {
                var dataset = ResourceManifestSerializer.FromJson<DataSourceProperties>(sourceDocument.Definition.GetRawText()).Dataset;
                KnowledgeInputFreshness.ValidateFallback(binding, dataset);
                var hasInputStore = dataset?.Structured?.Destination is not null
                    || DataSourceMaterializationBootstrapBinding.Read(sourceDocument) is not null;
                hasStoreInput |= hasInputStore;
                hasNativeInputWithoutStore |= dataset is not null && !hasInputStore;
                pending = true;
            }
            else
            {
                var resolved = await inputs.ResolveDependencyAsync(owner.ScopeRef, owner.Namespace, binding, ct);
                hasStoreInput |= resolved.Store is not null;
                hasNativeInputWithoutStore |= resolved.DatasetDependencyHash is not null && resolved.Store is null;
            }
        }
        var hasPlannedStructuredOutput = false;
        if (materialization is not null)
        {
            if (DataSourceMaterializationBootstrapBinding.IsPlanned(owner.ScopeRef, owner.Namespace, materialization, planning)
                && !await HasMappingTargetAsync(owner, materialization, ct))
                pending = hasPlannedStructuredOutput = true;
            else
                definition = definition with { StructuredOutput = await materializations.ResolveDesignAsync(owner.ScopeRef, owner.Namespace, materialization, ct) };
        }

        var existing = await resources.GetExactAsync<ProjectionResource>(owner, ct);
        if (pending)
        {
            if (hasNativeInputWithoutStore && !hasPlannedStructuredOutput)
                ProjectionCompositionService.ValidateNativeInput(definition, ProjectionCompositionService.AllowsDirectResult(definition),
                    hasStoreInput: false);
            ProjectionCompositionService.ValidateLifecycle(definition, hasStoreInput, hasPlannedStructuredOutput);
            if (existing is not null) throw new InvalidOperationException("bootstrap_projection_dependency_changed");
            planning.Register(Kind, owner.Name, owner.Namespace.Value, resource);
            return new(BootstrapResourceDisposition.Create, [new(Kind, owner.Name, BootstrapResourceDisposition.Create,
                "bootstrap_resource_dependency_pending")]);
        }
        var compiled = await projections.PreviewAsync(owner, definition, ct);
        if (existing is null) return WorkspaceBootstrapResource.Created(planning, Kind, owner.Name, owner.Namespace, resource);
        if (!Matches(existing.Value, compiled)) throw new InvalidOperationException("bootstrap_projection_dependency_changed");
        return new(BootstrapResourceDisposition.Skip);
    }

    public async Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, CancellationToken ct)
    {
        var owner = Address(resource, operation);
        var definition = Read(resource);
        if (DataSourceMaterializationBootstrapBinding.Read(resource) is { } declaration)
            definition = definition with { StructuredOutput = await materializations.ResolveDesignAsync(owner.ScopeRef, owner.Namespace, declaration, ct) };

        if (await resources.GetExactAsync<ProjectionResource>(owner, ct) is { } existing)
        {
            var compiled = await projections.PreviewAsync(owner, definition, ct);
            return Matches(existing.Value, compiled) ? BootstrapResourceApplyResult.Skipped : BootstrapResourceApplyResult.Conflict;
        }
        await projections.CreateAsync(new(owner.Name, definition, owner.ScopeRef, owner.Namespace), resource.Metadata, ct);
        return BootstrapResourceApplyResult.Created;
    }

    private async Task<bool> HasMappingTargetAsync(ScopedResourceAddress owner, DataSourceMaterializationBootstrapBinding.Declaration declaration,
        CancellationToken ct)
    {
        var address = declaration.Store.Address(StoreResourceKinds.Store, owner.ScopeRef, owner.Namespace);
        var target = await resources.GetExactAsync<StoreResource>(address, ct);
        var mapping = await resources.GetExactAsync<DataMaterializationResource>(
            declaration.Materialization.Address(owner.ScopeRef, owner.Namespace), ct);
        return target?.Value.ModelRevisions.Any(item => item.Version == declaration.ModelVersion) == true
            && mapping?.Value.Versions.Any(item => item.Version == declaration.Materialization.Version) == true;
    }

    private async Task<bool> CheckFlowAsync(ScopedResourceAddress owner, KnowledgeFlowTarget? target, string contract,
        BootstrapPlanningContext planned, CancellationToken ct)
    {
        if (target is null) throw new InvalidOperationException("bootstrap_projection_flow_required");
        try
        {
            var resolved = await flows.ResolveAsync(owner.ScopeRef, owner.Namespace, target, ct);
            if (resolved.Contract != contract) throw new InvalidOperationException("bootstrap_projection_flow_contract_invalid");
            await flows.ValidatePinnedAsync(resolved, ct);
            return false;
        }
        catch (KnowledgeSourceValidationException error) when (error.Code == "knowledge_source_flow_unavailable"
            && (target.ScopeRef ?? owner.ScopeRef) == owner.ScopeRef
            && planned.TryGetDocument(FlowResourceKinds.Flow, target.Name, (target.Namespace ?? owner.Namespace).Value, out var document))
        {
            var flow = WorkspaceBootstrapResource.Parse<DeclarativeResourceEnvelope<DeclarativeFlowDefinition>>(document).Definition;
            if (!flow.Publish || (target.UseActiveVersion ? !flow.Activate : target.Version != flow.Version)
                || flow.Metadata.GetValueOrDefault(FlowMetadataKeys.Contract) != contract)
                throw new InvalidOperationException("bootstrap_projection_flow_contract_invalid");
            return true;
        }
    }

    private ScopedResourceAddress Address(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation) =>
        new(DataSourceProfileBootstrapResourceHandler.TargetScope(operation), resource.Metadata.Namespace, Kind, resource.Metadata.Name);

    private static ProjectionDefinition Read(BootstrapResourceDocument resource)
    {
        var json = JsonNode.Parse(resource.Definition.GetRawText())!.AsObject();
        json.Remove("materializationBinding");
        var definition = ResourceManifestSerializer.FromJson<ProjectionDefinition>(json.ToJsonString());
        if (definition.StructuredOutput is not null)
            throw new InvalidOperationException("bootstrap_projection_use_named_materialization");
        return definition;
    }

    private static bool Matches(ProjectionResource existing, ProjectionResource compiled) =>
        existing.Composition?.DependencyHash == compiled.Composition?.DependencyHash
        && KnowledgeDefinitionSemantics.ExecutionEquals(existing.Definition, compiled.Definition);
}
