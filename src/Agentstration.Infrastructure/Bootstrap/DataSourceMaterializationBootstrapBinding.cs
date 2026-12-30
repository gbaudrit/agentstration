using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class DataSourceMaterializationBootstrapBinding(StoreService spaces, DataMaterializationService materializations,
    DataMaterializationBindingService bindings)
{
    internal static Declaration? Read(BootstrapResourceDocument document)
    {
        if (!document.Definition.TryGetProperty("materializationBinding", out var binding)) return null;
        var declared = binding.Deserialize<Declaration>(JsonSerializerOptions.Web);
        if (declared is not { Materialization: not null, Store: not null } || string.IsNullOrWhiteSpace(declared.ModelVersion))
            throw new InvalidOperationException("bootstrap_data_source_materialization_required");
        return declared;
    }

    internal static bool IsPlanned(DataSourceResource source, Declaration declaration, BootstrapPlanningContext planning)
    {
        if (source.Definition.Dataset?.Acquisition is null || source.Definition.Dataset.Storage is not null
            || source.Definition.Dataset.Structured is not null)
            throw new InvalidOperationException("bootstrap_data_source_materialization_invalid");
        return IsPlanned(source.ScopeRef!.Value, source.Namespace, declaration, planning);
    }

    internal static bool IsPlanned(ResourceScopeRef scope, ResourceNamespace ns, Declaration declaration, BootstrapPlanningContext planning)
    {
        var model = declaration.Materialization.Address(scope, ns);
        var space = declaration.Store.Address(StoreResourceKinds.Store, scope, ns);
        var plannedMaterialization = StoreBootstrapResourceHandler.Planned(planning, model, scope);
        var plannedSpace = StoreBootstrapResourceHandler.Planned(planning, space, scope);
        if (plannedMaterialization && planning.TryGetDocument(model.Kind, model.Name, model.Namespace.Value, out var modelDocument)
            && modelDocument.Definition.GetProperty("version").GetString() != declaration.Materialization.Version)
            throw new InvalidOperationException("bootstrap_materialization_version_unavailable");
        if (plannedSpace && planning.TryGetDocument(space.Kind, space.Name, space.Namespace.Value, out var spaceDocument))
        {
            if (!spaceDocument.Definition.TryGetProperty("modelVersion", out var revision) || revision.GetString() != declaration.ModelVersion)
                throw new InvalidOperationException("bootstrap_data_source_model_unavailable");
            if (spaceDocument.Definition.TryGetProperty("materialization", out var adopted)
                && adopted.Deserialize<BootstrapMaterializationName>(JsonSerializerOptions.Web) is { } selection
                && DataMaterializationBootstrapResourceHandler.PlannedTarget(planning, model, declaration.Materialization.Version, scope) is { } expected
                && DataMaterializationBootstrapResourceHandler.PlannedTarget(planning, selection.Address(scope, space.Namespace),
                    selection.Version, scope) is { } target && !DataMaterializationService.SameDefinition(expected.Model, target.Model))
                throw new InvalidOperationException("bootstrap_data_source_model_incompatible");
        }
        return plannedMaterialization || plannedSpace;
    }

    internal async Task<DataSourceResource> ResolveAsync(DataSourceResource source, Declaration declaration, CancellationToken ct)
    {
        var design = await ResolveDesignAsync(source.ScopeRef!.Value, source.Namespace, declaration, ct);
        var dataset = source.Definition.Dataset ?? throw new InvalidOperationException("bootstrap_data_source_dataset_required");
        return source with { Definition = source.Definition with { Dataset = dataset with { Structured = design } } };
    }

    internal async Task<StructuredIngestionDesign> ResolveDesignAsync(ResourceScopeRef scope, ResourceNamespace ns,
        Declaration declaration, CancellationToken ct)
    {
        var address = declaration.Store.Address(StoreResourceKinds.Store, scope, ns);
        var space = (await spaces.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct)).Value;
        var revision = space.ModelRevisions.SingleOrDefault(candidate => candidate.Version == declaration.ModelVersion)
            ?? throw new InvalidOperationException("bootstrap_data_source_model_unavailable");
        var reference = await StoreBootstrapResourceHandler.ResolveReferenceAsync(materializations, declaration.Materialization, scope, ns, ct);
        var version = await materializations.ResolveAsync(reference, scope, ct);
        var set = revision.EntitySets.SingleOrDefault(candidate => candidate.Name == version.Mapping.TargetEntitySet)
            ?? throw new InvalidOperationException("bootstrap_data_source_entity_set_unavailable");
        return await bindings.BindAsync(new(reference, new(address, space.Uid, revision.Uid), set.Uid,
            TechnicalAdaptation: declaration.TechnicalAdaptation), ct);
    }

    internal sealed record Declaration(BootstrapMaterializationName Materialization, BootstrapResourceName Store,
        string ModelVersion, SchemaVersionReference? TechnicalAdaptation = null);
}
