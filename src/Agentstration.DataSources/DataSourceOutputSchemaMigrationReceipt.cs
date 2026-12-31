using System.Buffers;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.DataSources;

internal sealed record DataSourceOutputSchemaPublication(ScopedResourceAddress Schema, Guid SchemaUid, long SchemaGeneration,
    Guid PublicationUid, string Version, string ETag, string DefinitionHash)
{
    internal ScopedResourceAddress PublicationAddress() => new(Schema.ScopeRef, Schema.Namespace, SchemaResourceKinds.SchemaVersion,
        SchemaManagementService.VersionResourceName(Schema.Name, Version));

    internal SchemaBinding Binding() => new()
    {
        Reference = new() { Name = Schema.Name, Version = Version, Namespace = Schema.Namespace, ScopeRef = Schema.ScopeRef }
    };

    internal bool Matches(SchemaBindingSnapshot? snapshot) => snapshot is { Source: { } reference, Derivation: null, ArtifactContent: null }
        && snapshot.Path == "$.dataset.outputSchema" && Matches(reference, null, null)
        && snapshot.SchemaUid == SchemaUid && snapshot.SchemaGeneration == SchemaGeneration
        && snapshot.Format == SchemaFormatIds.JsonSchema && snapshot.Dialect is null or BuiltinJsonSchemaFormatHandler.Draft202012
        && snapshot.DefinitionHash == DefinitionHash && snapshot.ParentDefinitionHash == DefinitionHash
        && snapshot.Content.ValueKind != JsonValueKind.Undefined
        && JsonSchemaSelection.DefinitionHash(snapshot.Format, snapshot.Dialect, snapshot.Content, published: true) == DefinitionHash;

    internal bool Matches(SchemaVersionReference reference, ResourceScopeRef? defaultScope, ResourceNamespace? defaultNamespace) =>
        (reference.ScopeRef ?? defaultScope) == Schema.ScopeRef && (reference.Namespace ?? defaultNamespace) == Schema.Namespace
        && reference.Name == Schema.Name && reference.Version == Version && string.IsNullOrEmpty(reference.SchemaPath);
}

internal sealed record DataSourceOutputSchemaMigrationProof(Guid ApplicationId, string ActionKey,
    ScopedResourceAddress Consumer, Guid ConsumerUid, long ConsumerGeneration, string ConsumerETag,
    DataSourceOutputSchemaPublication Previous, DataSourceOutputSchemaPublication Successor)
{
    private static readonly SearchValues<char> DigestAlphabet = SearchValues.Create("0123456789abcdef");

    internal void Validate()
    {
        if (ApplicationId == Guid.Empty || !IsDigest(ActionKey) || ConsumerUid == Guid.Empty || !Metadata(Consumer.Name)
            || Consumer.Kind != DataSourceResourceKinds.DataSource || ConsumerGeneration is < 1 or long.MaxValue || !Metadata(ConsumerETag)
            || !IsPublication(Previous, Consumer.ScopeRef) || !IsPublication(Successor, Consumer.ScopeRef)
            || Previous.SchemaUid == Successor.SchemaUid || Previous.PublicationUid == Successor.PublicationUid
            || Previous.Schema == Successor.Schema || Previous.DefinitionHash != Successor.DefinitionHash)
            throw new DataSourceValidationException("data_source_schema_migration_invalid", "An exact compatible output Schema migration proof is required.");
    }

    internal DataSourceResource Update(StoredResource<DataSourceResource> current, SchemaBindingSnapshot successor)
    {
        var source = current.Value;
        if (source.Generation != ConsumerGeneration || current.ETag != ConsumerETag || !MatchesConsumer(source, Previous)
            || !Successor.Matches(successor))
            throw new ResourceConcurrencyException("The approved Data Source output Schema or revision has changed.");
        var dataset = source.Definition.Dataset! with { OutputSchemaBinding = Successor.Binding(), OutputSchemaSnapshot = successor };
        return source with { Generation = checked(ConsumerGeneration + 1), Definition = source.Definition with { Dataset = dataset } };
    }

    internal bool MatchesConsumer(DataSourceResource source, DataSourceOutputSchemaPublication publication) =>
        source.Uid == ConsumerUid && source.ScopeRef == Consumer.ScopeRef && source.Address == Consumer.Address
        && source.Governance is { IsManaged: false, Origin.Kind: ResourceOriginKind.User }
        && source.Definition is { Enabled: true, Dataset: { } dataset }
        && dataset.OutputSchemaBinding is { Inline: null, Reference: { } binding }
        && publication.Matches(binding, source.ScopeRef, source.Namespace) && publication.Matches(dataset.OutputSchemaSnapshot);

    private static bool IsPublication(DataSourceOutputSchemaPublication? value, ResourceScopeRef owner) =>
        value is { Schema.Kind: SchemaResourceKinds.Schema, SchemaGeneration: >= 1 } && value.Schema.ScopeRef == owner
        && !string.IsNullOrWhiteSpace(value.Schema.Name) && value.Schema.Name.Length <= 128
        && value.SchemaUid != Guid.Empty && value.PublicationUid != Guid.Empty && value.PublicationUid != value.SchemaUid
        && value.Version is { Length: > 0 and <= 64 }
        && value.Version.All(character => char.IsLetterOrDigit(character) || character is '.' or '-')
        && Metadata(value.ETag) && IsDigest(value.DefinitionHash);

    private static bool IsDigest(string? value) => value is { Length: 71 } && value.StartsWith("sha256:", StringComparison.Ordinal)
        && value.AsSpan(7).IndexOfAnyExcept(DigestAlphabet) < 0;

    private static bool Metadata(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256;
}

internal sealed record DataSourceOutputSchemaMigrationReceipt(DataSourceOutputSchemaMigrationProof Proof, long Generation, string ETag);

internal interface IDataSourceOutputSchemaMigrationStore
{
    Task<StoredResource<DataSourceResource>> ApplyOutputSchemaMigrationWithReceiptAsync(DataSourceOutputSchemaMigrationProof proof,
        SchemaBindingSnapshot successor, CancellationToken cancellationToken);

    Task<DataSourceOutputSchemaMigrationReceipt?> FindOutputSchemaMigrationAsync(DataSourceOutputSchemaMigrationProof proof,
        CancellationToken cancellationToken);
}

internal static class DataSourceOutputSchemaMigrationReceiptDocument
{
    private const string Property = "$dataSourceOutputSchemaMigration";

    internal static string Serialize(DataSourceResource source, DataSourceOutputSchemaMigrationProof proof, JsonSerializerOptions options)
    {
        var payload = JsonSerializer.SerializeToNode(source, options)!.AsObject();
        var receipt = new DataSourceOutputSchemaMigrationReceipt(proof, source.Generation, source.ETag!);
        payload.Add(Property, JsonSerializer.SerializeToNode(receipt, options));
        return payload.ToJsonString(options);
    }

    internal static DataSourceOutputSchemaMigrationReceipt? Read(string payload, StoredResource<DataSourceResource> current,
        DataSourceOutputSchemaMigrationProof proof, JsonSerializerOptions options)
    {
        using var document = JsonDocument.Parse(payload);
        if (!document.RootElement.TryGetProperty(Property, out var value)) return null;
        var receipt = value.Deserialize<DataSourceOutputSchemaMigrationReceipt>(options);
        return receipt?.Proof == proof && receipt.Generation == current.Value.Generation && receipt.ETag == current.ETag
            && current.Value.Generation == checked(proof.ConsumerGeneration + 1) && current.ETag != proof.ConsumerETag
            && proof.MatchesConsumer(current.Value, proof.Successor) ? receipt : null;
    }
}
