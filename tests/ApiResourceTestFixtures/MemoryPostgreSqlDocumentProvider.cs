using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Extensions.PostgreSql;
using Asc.Samples.StructuredDocuments;

namespace Agentstration.Management.Tests;

internal sealed class MemoryPostgreSqlDocumentProvider(MemoryDocumentProvider inner, PostgreSqlDocumentProvider? modelProvider = null)
    : IAscDocumentProvider, IAscDocumentPublisher, IAscDocumentSubsetProvider, IAscStructuredMaterializer
{
    public string ProviderId => "postgresql-jsonb";
    public string ProviderVersion => "1.0.0";
    public JsonElement ConfigurationSchema => PostgreSqlStorageTypes.ConfigurationSchema;
    public JsonElement DocumentSchema => modelProvider?.DocumentSchema ?? inner.DocumentSchema;
    public IReadOnlyList<AscQueryProfileDescriptor> QueryProfiles => modelProvider?.QueryProfiles ?? inner.QueryProfiles;
    public IReadOnlyList<AscStructuredCapability> StructuredCapabilities => modelProvider?.StructuredCapabilities ?? [];
    public ValueTask<AscStructuredCheck> CheckModelAsync(AscDocumentContext context, CancellationToken ct) =>
        ModelProvider().CheckModelAsync(context, ct);
    public ValueTask<IReadOnlyList<AscDocumentInput>> MaterializeAsync(AscDocumentContext context, AscStructuredIngest input, CancellationToken ct) =>
        ModelProvider().MaterializeAsync(context, input, ct);

    private PostgreSqlDocumentProvider ModelProvider() => modelProvider
        ?? throw new AscException("unsupported_capability", "This fixture has no adopted Store model.");
    public ValueTask<AscDocument> GetAsync(AscDocumentContext c, AscDocumentGet r, CancellationToken ct) => inner.GetAsync(c, r, ct);
    public ValueTask<AscDocument> PutAsync(AscDocumentContext c, AscDocumentPut r, CancellationToken ct) => inner.PutAsync(c, r, ct);
    public ValueTask<AscDocumentDeleted> DeleteAsync(AscDocumentContext c, AscDocumentDelete r, CancellationToken ct) => inner.DeleteAsync(c, r, ct);
    public ValueTask<AscDocumentProviderPage> QueryAsync(AscDocumentContext c, AscDocumentQuery r, string? p, CancellationToken ct) => inner.QueryAsync(c, r, p, ct);
    public ValueTask<AscDocumentPublication> PrepareAsync(AscDocumentContext c, AscDocumentPrepare r, CancellationToken ct) => inner.PrepareAsync(c, r, ct);
    public ValueTask<AscDocumentPublication> SealAsync(AscDocumentContext c, AscDocumentPublicationRequest r, CancellationToken ct) => inner.SealAsync(c, r, ct);
    public ValueTask<AscDocumentPublication> InspectAsync(AscDocumentContext c, AscDocumentPublicationRequest r, CancellationToken ct) => inner.InspectAsync(c, r, ct);
    public ValueTask RetireAsync(AscDocumentContext c, AscDocumentPublicationRequest r, CancellationToken ct) => inner.RetireAsync(c, r, ct);
}
