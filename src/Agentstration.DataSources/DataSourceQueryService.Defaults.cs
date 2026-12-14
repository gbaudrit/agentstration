using System.Collections.Concurrent;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.DataSources;

public sealed partial class DataSourceQueryService
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> defaultGates = new();
    public static string DefaultName(Guid sourceUid) => $"get-{sourceUid:N}";

    public async Task<DataSourceQueryResource?> EnsureDefaultAsync(ResourceScopeRef scope, ResourceReference source, Guid sourceUid,
        CancellationToken ct)
    {
        await EnsureOwnerAsync(DataSourcePermissions.CreateQuery, scope, ct);
        await EnsureOwnerAsync(DataSourcePermissions.UpdateQuery, scope, ct);
        await EnsureOwnerAsync(DataSourcePermissions.PublishQueryVersion, scope, ct);
        var ns = source.Namespace ?? ResourceNamespace.Default;
        var name = DefaultName(sourceUid);
        var gate = defaultGates.GetOrAdd(sourceUid, _ => new(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var existing = await resources.GetExactAsync<DataSourceQueryResource>(new(scope, ns, DataSourceResourceKinds.DataSourceQuery, name), ct);
            DataSourceDocumentDescription description;
            try { description = await documents.AuthoringForQueryAsync(source, sourceUid, scope, null, modelOnly: false, ct); }
            catch (DataSourceValidationException error) when (error.Code == "data_source_document_acquisition_unavailable")
            { return existing?.Value; }

            var definition = new DataSourceQueryProperties
            {
                DisplayName = "get",
                Selection = description.Selection,
                Query = JsonSerializer.SerializeToElement(new { })
            };
            var shape = DescribeShape(definition, description.Documents);
            if (shape is null) return existing?.Value;
            definition = Normalize(definition with
            {
                Fields = shape.AvailableFields.Select(field =>
                new DataSourceQueryField(field.Name, Filter: field.FilterOperators.Count > 0, Sort: field.CanSort)).ToArray()
            });
            if (existing is not null && existing.Value.Definition.Selection.SourceUid != sourceUid)
                throw Error("data_source_query_source_immutable");
            var saved = existing is null ? await CreateAsync(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = DataSourceResourceKinds.DataSourceQuery,
                Metadata = new() { Name = name, Namespace = ns },
                ScopeRef = scope,
                Definition = definition
            }, managed: true, ct)
            : Digest(existing.Value.Definition) == Digest(definition) ? existing
                : await UpdateAsync(scope, ns, name, definition, existing.ETag, true, ct);
            var versions = await VersionsAsync(saved.Value, ct);
            if (versions.FirstOrDefault()?.DefinitionDigest != Digest(saved.Value.Definition))
                await PublishAsync(scope, ns, name, $"1.0.{versions.Count}", saved.ETag, ct);
            return saved.Value;
        }
        finally { gate.Release(); }
    }
}
