using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Bootstrap.Contracts;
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

    public Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, CancellationToken ct) =>
        PlanAsync(resource, operation, planning, null, ct);

    internal Task<BootstrapResourcePlanResult> PlanRetainedVariantAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, BootstrapRetainedProjectionFlow retained,
        CancellationToken ct) => PlanAsync(resource, operation, planning, retained, ct);

    private async Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource,
        BootstrapResourceOperationContext operation, BootstrapPlanningContext planning, BootstrapRetainedProjectionFlow? retained, CancellationToken ct)
    {
        var owner = Address(resource, operation);
        var definition = Read(resource);
        if (retained is not null)
        {
            if (retained.Projection.Address != owner || retained.Flow.Address.ScopeRef != owner.ScopeRef
                || definition.ProjectionFlow is not { UseActiveVersion: false } declared || declared.Version != retained.SourceVersion
                || declared.Name != retained.Flow.Address.Name || (declared.Namespace ?? owner.Namespace) != retained.Flow.Address.Namespace)
                throw new InvalidOperationException("bootstrap_projection_dependency_changed");
            definition = definition with { ProjectionFlow = declared with { Version = retained.Flow.Revision.Version } };
        }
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
            var output = await ReviewOutputAsync(owner, materialization, planning, ct);
            if (output is null)
                pending = hasPlannedStructuredOutput = true;
            else
                definition = definition with { StructuredOutput = output };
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
        if (retained is not null && (existing?.Value.PackVariantReceipt is not { } proof
            || existing.Value.Uid != retained.Projection.Revision.Uid || existing.Value.Generation != retained.Projection.Revision.Generation
            || existing.ETag != retained.Projection.Revision.ETag || proof.ApplicationId != retained.ApplicationUid
            || proof.ActionKey != retained.ActionKey || proof.FlowUid != retained.Flow.Revision.Uid
            || proof.FlowVersion != retained.Flow.Revision.Version || proof.FlowETag != retained.Flow.Revision.ETag
            || proof.FlowDefinitionHash != retained.DefinitionHash || compiled.Composition?.ProjectionFlow?.DefinitionHash != retained.DefinitionHash))
            throw new InvalidOperationException("bootstrap_projection_dependency_changed");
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

    private async Task<StructuredIngestionDesign?> ReviewOutputAsync(ScopedResourceAddress owner,
        DataSourceMaterializationBootstrapBinding.Declaration declaration, BootstrapPlanningContext planning, CancellationToken ct)
    {
        var scope = owner.ScopeRef;
        var store = declaration.Store.Address(StoreResourceKinds.Store, scope, owner.Namespace);
        var revision = (await resources.GetExactAsync<StoreResource>(store, ct))?.Value.ModelRevisions
            .SingleOrDefault(item => item.Version == declaration.ModelVersion);
        var mapping = await PublishedMappingAsync(declaration.Materialization, owner.Namespace);
        if (revision is not null && mapping is not null)
            return await materializations.ResolveDesignAsync(scope, owner.Namespace, declaration, ct);

        var target = mapping is null
            ? PlannedMapping(declaration.Materialization, owner.Namespace)
                ?? throw new InvalidOperationException("bootstrap_materialization_version_unavailable")
            : new(mapping.Target, mapping.Mapping.TargetEntitySet);
        if (revision is not null)
        {
            if (!revision.EntitySets.Any(set => set.Name == target.EntitySet)
                || !DataMaterializationService.SameDefinition(revision.Model, target.Model))
                throw new InvalidOperationException("bootstrap_data_source_model_incompatible");
            return null;
        }

        if (store.ScopeRef != scope
            || !planning.TryGetDocument(store.Kind, store.Name, store.Namespace.Value, out var document)
            || !document.Definition.TryGetProperty("modelVersion", out var version) || version.GetString() != declaration.ModelVersion
            || !document.Definition.TryGetProperty("materialization", out var adopted)
            || adopted.Deserialize<BootstrapMaterializationName>(JsonSerializerOptions.Web) is not { } adoption)
            throw new InvalidOperationException("bootstrap_data_source_model_unavailable");

        var publishedAdoption = await PublishedMappingAsync(adoption, store.Namespace);
        var plannedAdoption = publishedAdoption is null ? PlannedMapping(adoption, store.Namespace) : null;
        var model = publishedAdoption?.Target ?? plannedAdoption?.Model;
        if (model is null || !DataMaterializationService.SameDefinition(model, target.Model))
            throw new InvalidOperationException("bootstrap_data_source_model_incompatible");
        return null;

        async Task<DataMaterializationVersion?> PublishedMappingAsync(BootstrapMaterializationName name, ResourceNamespace ns) =>
            (await resources.GetExactAsync<DataMaterializationResource>(name.Address(scope, ns), ct))?.Value.Versions
                .SingleOrDefault(item => item.Version == name.Version);

        DataMaterializationBootstrapResourceHandler.TargetEvidence? PlannedMapping(BootstrapMaterializationName name, ResourceNamespace ns) =>
            DataMaterializationBootstrapResourceHandler.PlannedTarget(planning, name.Address(scope, ns), name.Version, scope);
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
