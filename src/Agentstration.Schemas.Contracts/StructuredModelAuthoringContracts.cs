using System.Text.Json;
using Agentstration.JsonSchemaToEdm;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Schemas.Contracts;

public sealed record StructuredModelPreviewRequest(
    SchemaBinding Source,
    StructuralSelection Selection,
    string EntityType,
    string EntitySet,
    string ModelNamespace = "Structured",
    string? BusinessKeySourceName = null,
    string GeneratedKeyName = "Id",
    SchemaBinding? ExistingModel = null);

public sealed record StructuredModelPreview(
    string Format, string Dialect, JsonElement? Model, StructuralMapping? Mapping,
    IReadOnlyList<ConversionDiagnostic> Diagnostics, JsonElement Evidence, string Fingerprint);

public sealed record CreateStructuredModelSchemaRequest(
    string Name, string DisplayName, ResourceNamespace Namespace, StructuredModelPreviewRequest Design, string ExpectedFingerprint,
    ResourceScopeRef? ScopeRef = null);

public interface IStructuredModelAuthoring
{
    Task<StructuredModelPreview> PreviewAsync(StructuredModelPreviewRequest request, CancellationToken cancellationToken);
    Task<StoredResource<SchemaResource>> CreateSchemaAsync(CreateStructuredModelSchemaRequest request, CancellationToken cancellationToken);
}
