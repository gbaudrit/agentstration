using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.DataSpaces;
using Agentstration.Functions;
using Agentstration.Identity.Contracts;
using Agentstration.JsonSchemaToEdm;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Microsoft.OData.Edm;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StructuredContentIngestion(
    DataSpaceService spaces, DataMaterializationService definitions, StructuredDataSpaceStorage storage, ISchemaBindingResolver bindings,
    TransformationFunctionService transformations, IStorageContentGateway content, DataSpaceMaterialization materializations, IResourceScopeOperations scopes,
    ICurrentRequestContext current, IScopedAuthorizationService authorization, AscStructuredIngestionLimits limits,
    StorageContentOptions storageLimits) : IStructuredIngestion
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public async Task<AcceptedStructuredIngestion> AdmitAsync(
        StructuredIngestionDesign design, ScopedResourceAddress producer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(design);
        await RequireWriteAsync(ct);
        return await ResolveDesignAsync(design, producer, ct);
    }

    internal async Task<AcceptedStructuredIngestion> ResolveDesignAsync(
        StructuredIngestionDesign design, ScopedResourceAddress producer, CancellationToken ct)
    {
        var consumer = scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        var target = await spaces.ResolveAsync(design.Destination, design.EntitySetUid, ct);
        var mapping = design.Mapping;
        var mappingVersion = design.MappingVersion;
        SchemaBindingSnapshot source;
        if (design.Materialization is { } reference)
        {
            if (design.LogicalSource is not null || mapping.ValueKind != JsonValueKind.Undefined)
                throw Error("mapping_invalid", "Choose a published materialization or an inline ingestion mapping.");
            var definition = await definitions.ResolveAsync(reference, consumer, ct);
            if (!DataMaterializationService.SameDefinition(definition.Target, target.Revision.Model)
                || definition.Mapping.TargetEntitySet != target.EntitySet.Name)
                throw Error("mapping_incompatible", "The adopted model or entity set differs from the published materialization.");
            source = definition.Source with { Path = "/logicalSource" };
            mapping = JsonSerializer.SerializeToElement(definition.Mapping, JsonSerializerOptions.Web);
            mappingVersion = definition.MappingVersion;
        }
        else
        {
            if (design.LogicalSource is null)
                throw Error("mapping_invalid", "A logical source schema is required for inline ingestion.");
            source = await bindings.ResolveAsync("/logicalSource", design.LogicalSource,
                new(consumer, producer.Namespace, SchemaFormatIds.JsonSchema), ct);
        }
        if (mappingVersion != DataMaterializationService.MappingVersion || mapping.ValueKind != JsonValueKind.Object
            || Encoding.UTF8.GetByteCount(mapping.GetRawText()) > limits.MaximumDefinitionBytes)
            throw Error("mapping_invalid", "A bounded structural mapping is required.");
        if (design.Materialization is null)
            ValidateMapping(target, source, mapping, ct);
        var adaptation = design.TechnicalAdaptation is { } adaptationReference
            ? await transformations.ResolveContentAdaptationAsync(adaptationReference, producer.ScopeRef, producer.Namespace, consumer, ct)
            : null;
        if (adaptation is not null && adaptation.Output.DefinitionHash != source.DefinitionHash
            && !JsonElement.DeepEquals(adaptation.Output.Content, source.Content))
            throw Error("adaptation_output_mismatch", "The technical adaptation must produce the admitted logical schema.");
        return new(design.Destination, design.EntitySetUid, source, mapping.Clone(), mappingVersion, producer, adaptation)
        { Materialization = design.Materialization };
    }

    private static void ValidateMapping(DataSpaceModelTarget target, SchemaBindingSnapshot source, JsonElement declaration, CancellationToken ct)
    {
        if (target.Revision.Model.Format != SchemaFormatIds.CsdlJson)
            throw Error("mapping_unsupported", "The model format has no structural mapping validator.");
        var model = target.Revision.Model;
        var parsed = BuiltinCsdlJsonFormatHandler.Parse(model.Content, model.Dialect, ct, out var edm);
        var entitySet = edm?.EntityContainer?.FindEntitySet(target.EntitySet.Name);
        if (!parsed.IsValid || entitySet is null)
            throw Error("mapping_target_invalid", "The exact target entity set is unavailable.");
        try
        {
            var mapping = declaration.Deserialize<StructuralMapping>(JsonSerializerOptions.Web)
                ?? throw new JsonException();
            if (mapping.Properties is not { Count: > 0 and <= 64 } || mapping.Key is null
                || mapping.TargetEntitySet != entitySet.Name || mapping.Key.Kind is not (KeySupplyKind.SourceProperty or KeySupplyKind.GeneratedGuid))
                throw new JsonException();
            var dialect = source.Dialect ?? BuiltinJsonSchemaFormatHandler.Draft202012;
            var selection = new StructuralSelection(mapping.SourcePointer, mapping.Properties.Select(ToSelection).ToArray());
            var options = new ConversionOptions(dialect,
                BusinessKeySourceName: mapping.Key.Kind == KeySupplyKind.SourceProperty ? mapping.Key.SourceName : null);
            var accepted = JsonSchemaConverter.MapToExisting(source.Content, selection, options, entitySet);
            if (accepted.Mapping is null)
                throw Error("mapping_incompatible", string.Join(" ", accepted.Diagnostics.Where(item => item.Severity == ConversionDiagnosticSeverity.Error)
                    .Take(3).Select(item => item.Message)));
            if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(accepted.Mapping, JsonSerializerOptions.Web),
                    JsonSerializer.SerializeToElement(mapping, JsonSerializerOptions.Web)))
                throw Error("mapping_incompatible", "The mapping differs from its validated source and target correspondence.");
        }
        catch (JsonException)
        { throw Error("mapping_invalid", "The structural mapping format is invalid."); }
    }

    private static PropertySelection ToSelection(PropertyMapping field)
    {
        if (field is null || field.Children is null) throw new JsonException();
        return new(field.SourceName, field.Children.Select(ToSelection).ToArray(), field.TargetName);
    }

    public Task<StructuredIngestionReceipt> PrepareAsync(AcceptedStructuredIngestion plan, string publicationId,
        string mediaType, Stream data, DateTimeOffset notAfter, CancellationToken ct) =>
        PrepareCoreAsync(plan, publicationId, mediaType, data, notAfter, null, ct);

    public Task<StructuredIngestionReceipt> PrepareWithProgressAsync(AcceptedStructuredIngestion plan, string publicationId,
        string mediaType, Stream data, DateTimeOffset notAfter, IProgress<(int Processed, int Total)> progress, CancellationToken ct) =>
        PrepareCoreAsync(plan, publicationId, mediaType, data, notAfter,
            new StorageDocumentGateway.DocumentProgress(progress, limits.MaximumRecordsPerPublication, requireExactTotal: false), ct);

    private async Task<StructuredIngestionReceipt> PrepareCoreAsync(AcceptedStructuredIngestion plan, string publicationId,
        string mediaType, Stream data, DateTimeOffset notAfter, IProgress<ModelContextProtocol.ProgressNotificationValue>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        await RequireWriteAsync(ct);
        using var buffer = new MemoryStream();
        var block = new byte[storageLimits.TransferChunkBytes];
        while (true)
        {
            var read = await data.ReadAsync(block.AsMemory(), ct);
            if (read == 0) break;
            if (buffer.Length + read > limits.MaximumInputBytes)
                throw InputLimit();
            await buffer.WriteAsync(block.AsMemory(0, read), ct);
        }
        return await PrepareBytesAsync(plan, publicationId, mediaType, buffer.ToArray(), notAfter, progress, ct);
    }

    public async Task<StructuredIngestionReceipt> PrepareRetainedAsync(AcceptedStructuredIngestion plan, string publicationId,
        StructuredRetainedInput input, DateTimeOffset notAfter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        await RequireWriteAsync(ct);
        if (!AscStructuredEvidence.IsDigest(input.ExpectedSha256))
            throw Error("reference_invalid", "An exact retained input digest is required.");
        var item = await content.StatAsync(input.Target, input.Reference, ct);
        if (item.Length < 0 || item.Length > limits.MaximumInputBytes)
            throw InputLimit();
        using var buffer = new MemoryStream((int)item.Length);
        var chunkBytes = Math.Min(storageLimits.TransferChunkBytes, Math.Min(storageLimits.MaximumReadBytes, input.Target.Policy.MaximumReadBytes));
        while (buffer.Length < item.Length)
        {
            var page = await content.ReadAsync(input.Target, input.Reference, buffer.Length,
                (int)Math.Min(chunkBytes, item.Length - buffer.Length), ct);
            var bytes = AscValidation.Content(page.ContentBase64, chunkBytes);
            if (page.Offset != buffer.Length || page.Item.Key != item.Key || page.Item.Version != item.Version
                || bytes.Length == 0 || buffer.Length + bytes.Length > item.Length
                || page.EndOfObject != (buffer.Length + bytes.Length == item.Length))
                throw Error("reference_changed", "Retained input evidence changed during transfer.");
            await buffer.WriteAsync(bytes, ct);
        }
        var original = buffer.ToArray();
        if (AscValidation.Digest(original) != input.ExpectedSha256)
            throw Error("reference_changed", "The retained input digest changed.");
        return await PrepareBytesAsync(plan, publicationId, input.MediaType, original, notAfter, null, ct);
    }

    public async Task SealAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt, CancellationToken ct)
    {
        await RequireWriteAsync(ct);
        var target = await spaces.ResolveAsync(plan.Destination, plan.EntitySetUid, ct);
        var proof = new AscDocumentPublication(receipt.PublicationId, receipt.Digest, receipt.Count, receipt.ModelDigest);
        _ = await storage.ExecuteAsync(target, Consumer(plan), null, proof, true,
            (client, token) => client.SealAsync(new("seal-" + receipt.PublicationId, receipt.PublicationId, receipt.Digest), token), ct);
    }

    public async Task ValidateRetentionSizeAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt,
        Action<StoragePublicationReference> validate, CancellationToken ct)
    {
        await RequireWriteAsync(ct);
        var target = await spaces.ResolveAsync(plan.Destination, plan.EntitySetUid, ct);
        // Reserve the largest encoded length and a 64-character digest before the sealed content is readable.
        validate(RetentionReference(target, plan, receipt) with { Length = storageLimits.MaximumObjectBytes });
    }

    public async Task<StoragePublicationReference> RetainAsync(
        AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt, CancellationToken ct)
    {
        await RequireWriteAsync(ct);
        var target = await spaces.ResolveAsync(plan.Destination, plan.EntitySetUid, ct);
        var reference = RetentionReference(target, plan, receipt);
        var bytes = await materializations.CollectAsync(target, reference.Target.Consumer, reference.DataSpace!, ct);
        return reference with { Length = bytes.Length, Sha256 = StorageRecordSets.Digest(bytes) };
    }

    private StoragePublicationReference RetentionReference(DataSpaceModelTarget target, AcceptedStructuredIngestion plan,
        StructuredIngestionReceipt receipt) =>
        new(new(target.Space.Definition.Storage, Consumer(plan), new(List: false, Stat: false, Read: true)), receipt.PublicationId,
            receipt.Digest, 0, receipt.Digest)
        {
            DataSpace = new(plan.Destination.Address, plan.Destination.Uid, plan.Destination.ModelRevisionUid,
                plan.EntitySetUid, receipt.PublicationId, receipt.Digest, receipt.ModelDigest, receipt.MappingDigest,
                receipt.AdaptationDigest, receipt.Members.Select(member => new DataSpaceMaterializedRecord(member.Id, member.ContentDigest)).ToArray())
        };

    private async Task<StructuredIngestionReceipt> PrepareBytesAsync(AcceptedStructuredIngestion plan,
        string publicationId, string mediaType, byte[] original, DateTimeOffset notAfter,
        IProgress<ModelContextProtocol.ProgressNotificationValue>? progress, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(plan.Destination, plan.EntitySetUid, ct);
        var normalized = mediaType.Split(';', 2)[0].Trim().ToLowerInvariant();
        JsonElement logical;
        try
        {
            if (normalized.EndsWith("+xml", StringComparison.Ordinal) || normalized is "application/xml" or "text/xml")
            {
                var adaptation = plan.Adaptation ?? throw Error("adaptation_required", "The native input needs an accepted adaptation.");
                var offset = original.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
                logical = await transformations.AdaptContentAsync(adaptation, JsonSerializer.SerializeToElement(StrictUtf8.GetString(original.AsSpan(offset))),
                    plan.Producer.ScopeRef, plan.Producer.Namespace, Consumer(plan).ConsumerScopeRef, ct);
            }
            else if ((normalized.EndsWith("+json", StringComparison.Ordinal) || normalized == "application/json") && plan.Adaptation is null)
            {
                using var document = JsonDocument.Parse(original, new JsonDocumentOptions { MaxDepth = limits.MaximumJsonDepth });
                logical = document.RootElement.Clone();
            }
            else throw Error("media_type_unsupported", "The input media type and accepted adaptation do not match.");
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        { throw Error("input_invalid", "The native content is invalid for its media type."); }

        if (JsonSerializer.SerializeToUtf8Bytes(logical, AscContract.JsonOptions).Length > limits.MaximumLogicalBytes)
            throw Error("logical_limit", FormattableString.Invariant($"The logical input exceeds the structured ingestion limit of {limits.MaximumLogicalBytes} bytes."));

        var source = plan.LogicalSource;
        var adapter = plan.Adaptation is { } pinned
            ? Definition(pinned.Declaration.Format, pinned.Declaration.Dialect ?? "1", pinned.Declaration.Source!.Version,
                JsonSerializer.SerializeToElement(new { pinned.Declaration.DefinitionHash, pinned.EngineContractDigest }, JsonSerializerOptions.Web))
            : null;
        var binding = new StructuredIngestionBinding(
            Definition(source.Format, source.Dialect ?? BuiltinJsonSchemaFormatHandler.Draft202012, source.Source?.Version ?? "inline", source.Content),
            Definition("structural-selection", plan.MappingVersion, plan.MappingVersion, plan.Mapping),
            CsdlDocumentModel.Ingestion, adapter);
        var request = new AscStructuredIngest("ingest-" + publicationId, notAfter, publicationId, logical,
            new(mediaType, AscValidation.Digest(original), adapter?.Digest));
        var receipt = await storage.ExecuteAsync(target, Consumer(plan), binding, null, true,
            async (client, token) =>
            {
                try
                {
                    var logicalDigest = AscStructuredEvidence.IngestionInputDigest(logical, plan.Mapping.GetProperty("sourcePointer").GetString()!, limits);
                    return await client.IngestAsync(request, logicalDigest, progress, token);
                }
                catch (AscException error) when (error.Code == "schema_validation")
                {
                    var path = error.SchemaViolation?.Path;
                    var origin = source.Source is { } schema ? $"schema:{schema.Name}/{schema.Version}" : "inline source schema";
                    throw DataContracts.Failure("data_space_provider_schema_validation", "ingestion-input", origin,
                        string.IsNullOrEmpty(path) ? "$" : path, error.SchemaViolation?.Keyword ?? "schema",
                        "value matching the source schema", "invalid value");
                }
            }, ct);
        return new(receipt.Publication.Id, receipt.Publication.Digest, receipt.Publication.SchemaDigest,
            receipt.Publication.Count, receipt.SourceDigest, receipt.Input.Digest, receipt.LogicalDigest, receipt.MappingDigest,
            receipt.Input.MediaType, receipt.Input.AdaptationDigest,
            receipt.Members.Select(member => new StructuredIngestionMember(member.RecordId, member.ContentDigest)).ToArray());
    }

    private StorageResolutionContext Consumer(AcceptedStructuredIngestion plan) =>
        new(scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace),
            ResourceAddress.Create(plan.Producer.Namespace, plan.Producer.Kind, plan.Producer.Name));

    private async Task RequireWriteAsync(CancellationToken ct)
    {
        if (current.AccessMode != ControlPlaneAccessMode.System)
        {
            await authorization.EnsureAsync(DataSpacePermissions.Ingest, scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace), ct);
        }
    }

    private static AscModelDefinition Definition(string format, string dialect, string version, JsonElement value) =>
        new(format, dialect, version, AscStructuredEvidence.Digest(value), value);

    private DataSpaceException InputLimit() =>
        Error("input_limit", FormattableString.Invariant($"The original input exceeds the structured ingestion limit of {limits.MaximumInputBytes} bytes."));

    private static DataSpaceException Error(string code, string message) => new("structured_ingestion_" + code, message);
}
