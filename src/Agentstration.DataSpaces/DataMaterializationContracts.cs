using System.Text.Json;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;

namespace Agentstration.DataSpaces;

public static class DataMaterializationKinds
{
    public const string DataMaterialization = "DataMaterialization";
}

public sealed record DataMaterializationReference(ScopedResourceAddress Address, Guid Uid, string Version, string Fingerprint);

public sealed record DataMaterializationDraft(
    SchemaBinding Source, StructuralSelection? Selection = null, SchemaBinding? Target = null,
    string EntityType = "Record", string EntitySet = "Records", string ModelNamespace = "Structured",
    string? BusinessKeySourceName = null, string GeneratedKeyName = "Id");

public sealed record DataMaterializationPreviewRequest(DataMaterializationDraft Draft,
    ResourceScopeRef ScopeRef, ResourceNamespace Namespace);

public sealed record DataMaterializationPreview(
    SchemaBindingSnapshot Source, SchemaBindingSnapshot? Target,
    MaterializationRecommendation Recommendation, StructuralSelection? Selection, StructuralMapping? Mapping,
    ConversionOptions Options, IReadOnlyList<ConversionDiagnostic> Diagnostics, string ConverterVersion,
    string? Fingerprint);

/// <summary>Exact reviewed authoring evidence. A version is never regenerated at execution.</summary>
public sealed record DataMaterializationVersion(string Version, string Fingerprint,
    SchemaBindingSnapshot Source, SchemaBindingSnapshot Target, StructuralSelection Selection, StructuralMapping Mapping,
    string MappingVersion, string ConversionProfile, string ConverterVersion, ConversionOptions Options,
    IReadOnlyList<ConversionDiagnostic> Diagnostics, DateTimeOffset PublishedAt, string AuthoringDigest);

public sealed record DataMaterializationResource : Resource
{
    public required string DisplayName { get; init; }
    public IReadOnlyList<DataMaterializationVersion> Versions { get; init; } = [];
}

public sealed record PublishDataMaterializationRequest(string Name, string DisplayName, string Version,
    DataMaterializationPreviewRequest Design, string ExpectedFingerprint, string? ExpectedETag = null);

public sealed record BindDataMaterializationRequest(DataMaterializationReference Materialization,
    DataSpaceReference? ExistingSpace = null, Guid? EntitySetUid = null, CreateDataSpaceRequest? NewSpace = null,
    string? ModelVersion = null, SchemaVersionReference? TechnicalAdaptation = null,
    CreateMaterializationSchema? SharedSchema = null);

public sealed record CreateMaterializationSchema(string Name, string DisplayName, string Version);

public sealed record ConfirmDataMaterializationRequest(PublishDataMaterializationRequest Publication,
    DataSpaceReference? ExistingSpace = null, Guid? EntitySetUid = null, CreateDataSpaceRequest? NewSpace = null,
    string? ModelVersion = null, SchemaVersionReference? TechnicalAdaptation = null,
    CreateMaterializationSchema? SharedSchema = null);

public sealed record PreviewDataMaterializationSampleRequest(string SampleId,
    DataMaterializationPreviewRequest Design, string ExpectedFingerprint, SchemaVersionReference? TechnicalAdaptation = null);

public sealed record DataMaterializationSamplePreview(int ObservedCount, IReadOnlyList<JsonElement> Records);

public interface IDataMaterializationSamples
{
    Task<DataMaterializationSamplePreview> PreviewAsync(PreviewDataMaterializationSampleRequest request, CancellationToken ct);
}

/// <summary>Portable effective model and mapping. Bindings may resolve locally without using environment-specific UIDs.</summary>
public sealed record DataMaterializationEffectiveDefinition(SchemaBinding Source, SchemaBinding Target,
    StructuralSelection Selection, StructuralMapping Mapping, ConversionOptions Options,
    string ConversionProfile, string ConverterVersion, string MappingVersion = "1");
