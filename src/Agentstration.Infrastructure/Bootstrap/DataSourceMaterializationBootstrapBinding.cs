using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.DataSpaces;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Infrastructure.Bootstrap;

public sealed class DataSourceMaterializationBootstrapBinding(DataSpaceService spaces, DataMaterializationService materializations,
    DataMaterializationBindingService bindings)
{
    internal static Declaration? Read(BootstrapResourceDocument document) =>
        document.Definition.TryGetProperty("materializationBinding", out var binding)
            ? binding.Deserialize<Declaration>(JsonSerializerOptions.Web)
                ?? throw new InvalidOperationException("bootstrap_data_source_materialization_required")
            : null;

    internal static bool IsPlanned(DataSourceResource source, Declaration declaration, BootstrapPlanningContext planning)
    {
        var scope = source.ScopeRef!.Value;
        var model = declaration.Materialization.Address(scope, source.Namespace);
        var space = declaration.DataSpace.Address(DataSpaceResourceKinds.DataSpace, scope, source.Namespace);
        if (source.Definition.Dataset?.Acquisition is null || source.Definition.Dataset.Storage is not null
            || source.Definition.Dataset.Structured is not null)
            throw new InvalidOperationException("bootstrap_data_source_materialization_invalid");
        var plannedMaterialization = DataSpaceBootstrapResourceHandler.Planned(planning, model, scope);
        var plannedSpace = DataSpaceBootstrapResourceHandler.Planned(planning, space, scope);
        if (plannedMaterialization && planning.TryGetDocument(model.Kind, model.Name, model.Namespace.Value, out var modelDocument)
            && modelDocument.Definition.GetProperty("version").GetString() != declaration.Materialization.Version)
            throw new InvalidOperationException("bootstrap_materialization_version_unavailable");
        if (plannedSpace && planning.TryGetDocument(space.Kind, space.Name, space.Namespace.Value, out var spaceDocument)
            && spaceDocument.Definition.GetProperty("modelVersion").GetString() != declaration.ModelVersion)
            throw new InvalidOperationException("bootstrap_data_source_model_unavailable");
        return plannedMaterialization || plannedSpace;
    }

    internal async Task<DataSourceResource> ResolveAsync(DataSourceResource source, Declaration declaration, CancellationToken ct)
    {
        var scope = source.ScopeRef!.Value;
        var address = declaration.DataSpace.Address(DataSpaceResourceKinds.DataSpace, scope, source.Namespace);
        var space = (await spaces.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct)).Value;
        var revision = space.ModelRevisions.SingleOrDefault(candidate => candidate.Version == declaration.ModelVersion)
            ?? throw new InvalidOperationException("bootstrap_data_source_model_unavailable");
        var reference = await DataSpaceBootstrapResourceHandler.ResolveReferenceAsync(materializations, declaration.Materialization, scope, source.Namespace, ct);
        var version = await materializations.ResolveAsync(reference, scope, ct);
        var set = revision.EntitySets.SingleOrDefault(candidate => candidate.Name == version.Mapping.TargetEntitySet)
            ?? throw new InvalidOperationException("bootstrap_data_source_entity_set_unavailable");
        var design = await bindings.BindAsync(new(reference, new(address, space.Uid, revision.Uid), set.Uid,
            TechnicalAdaptation: declaration.TechnicalAdaptation), ct);
        var dataset = source.Definition.Dataset ?? throw new InvalidOperationException("bootstrap_data_source_dataset_required");
        return source with { Definition = source.Definition with { Dataset = dataset with { Structured = design } } };
    }

    internal sealed record Declaration(BootstrapMaterializationName Materialization, BootstrapResourceName DataSpace,
        string ModelVersion, SchemaVersionReference? TechnicalAdaptation = null);
}
