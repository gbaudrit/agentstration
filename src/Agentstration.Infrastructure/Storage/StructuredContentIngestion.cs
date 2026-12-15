using System.Text;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.DataSources.Contracts;
using Agentstration.Functions;
using Agentstration.Identity.Contracts;
using Agentstration.JsonSchemaToEdm;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.OData.Edm;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StructuredContentIngestion(
    StoreService spaces, DataMaterializationService definitions, StructuredStoreStorage storage, ISchemaBindingResolver bindings,
    TransformationFunctionService transformations, IStorageContentGateway content, StoreMaterialization materializations, IResourceScopeOperations scopes,
    ICurrentRequestContext current, IAuthorizationService authorization, AscStructuredIngestionLimits limits,
    StorageContentOptions storageLimits, IResourceIdentityCatalog identities, IResourceAccessPolicyService access, IResourceStore resources, TimeProvider clock) : IStructuredIngestion
{
    public async Task<AcceptedStructuredIngestion> AdmitAsync(
        StructuredIngestionDesign design, ScopedResourceAddress producer, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(design);
        var consumer = scopes.DefaultScopeRef(StoreResourceKinds.Store);
        var target = await spaces.ResolveAsync(design.Destination, design.EntitySetUid, ct);
        var binding = StoreProducerRegistry.DemandWrite(target.Space, producer, design.EntitySetUid, design.Materialization);
        await RequireWriteAsync(ct);
        var producerRevision = binding?.Configuration.Producer;
        if ((producerRevision is null || binding?.AutomaticallyReserved == true) && producer.Kind is "DataSource" or "Projection")
        {
            Resource? definition = producer.Kind == DataSourceResourceKinds.DataSource
                ? (await resources.GetExactAsync<DataSourceResource>(producer, ct))?.Value
                : (await resources.GetExactAsync<ProjectionResource>(producer, ct))?.Value;
            if (definition is not null)
            {
                if (producerRevision is { } reserved && reserved.Uid != definition.Uid) throw ProducerChanged();
                producerRevision = new(producer, definition.Uid, definition.Generation);
            }
        }
        if (producerRevision is not null)
            await StoreProducerRegistry.RequireProducerAsync(identities, access, producerRevision, consumer, ct);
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
        { Materialization = design.Materialization, ProducerRevision = producerRevision };
    }

    private static void ValidateMapping(StoreModelTarget target, SchemaBindingSnapshot source, JsonElement declaration, CancellationToken ct)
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
        var original = await StructuredIngestionInput.ReadAsync(data, storageLimits.TransferChunkBytes, limits.MaximumInputBytes, ct);
        return await PrepareBytesAsync(plan, publicationId, mediaType, original, notAfter, progress, ct);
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
            throw StructuredIngestionInput.InputLimit(limits.MaximumInputBytes);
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

    public Task SealAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt, CancellationToken ct) =>
        SealCoreAsync(plan, receipt, null, ct);

    public Task SealAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt,
        Guid executionUid, DateTimeOffset acquiredAt, CancellationToken ct) =>
        SealCoreAsync(plan, receipt, (executionUid, acquiredAt), ct);

    private async Task SealCoreAsync(AcceptedStructuredIngestion plan, StructuredIngestionReceipt receipt,
        (Guid ExecutionUid, DateTimeOffset AcquiredAt)? execution, CancellationToken ct)
    {
        await RequireWriteAsync(ct);
        var target = await spaces.ResolveAsync(plan.Destination, plan.EntitySetUid, ct);
        await RequireProducerAsync(target.Space, plan, ct);
        var proof = new AscDocumentPublication(receipt.PublicationId, receipt.Digest, receipt.Count, receipt.ModelDigest);
        _ = await storage.ExecuteAsync(target, Consumer(plan), "seal", null, proof, true,
            (client, token) => client.SealAsync(new("seal-" + receipt.PublicationId, receipt.PublicationId, receipt.Digest), token), ct);
        if (execution is { } exact && plan.ProducerRevision is not null)
            await RecordPublicationAsync(plan, new(exact.ExecutionUid, receipt.PublicationId, receipt.Digest,
                exact.AcquiredAt, clock.GetUtcNow()), ct);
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
        var bytes = await materializations.CollectAsync(target, reference.Target.Consumer, reference.Store!, ct);
        return reference with { Length = bytes.Length, Sha256 = StorageRecordSets.Digest(bytes) };
    }

    private StoragePublicationReference RetentionReference(StoreModelTarget target, AcceptedStructuredIngestion plan,
        StructuredIngestionReceipt receipt) =>
        new(new(target.Space.Definition.Storage, Consumer(plan), new(List: false, Stat: false, Read: true)), receipt.PublicationId,
            receipt.Digest, 0, receipt.Digest)
        {
            Store = new(plan.Destination.Address, plan.Destination.Uid, plan.Destination.ModelRevisionUid,
                plan.EntitySetUid, receipt.PublicationId, receipt.Digest, receipt.ModelDigest, receipt.MappingDigest,
                receipt.AdaptationDigest, receipt.Members.Select(member => new StoreMaterializedRecord(member.Id, member.ContentDigest)).ToArray())
        };

    private async Task<StructuredIngestionReceipt> PrepareBytesAsync(AcceptedStructuredIngestion plan,
        string publicationId, string mediaType, byte[] original, DateTimeOffset notAfter,
        IProgress<ModelContextProtocol.ProgressNotificationValue>? progress, CancellationToken ct)
    {
        var target = await spaces.ResolveAsync(plan.Destination, plan.EntitySetUid, ct);
        await RequireProducerAsync(target.Space, plan, ct);
        var logical = await StructuredIngestionInput.ToLogicalAsync(mediaType, original, limits,
            plan.Adaptation is { } adaptation
                ? (value, token) => transformations.AdaptContentAsync(adaptation, value, plan.Producer.ScopeRef,
                    plan.Producer.Namespace, Consumer(plan).ConsumerScopeRef, token)
                : null,
            ct);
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
        var receipt = await storage.ExecuteAsync(target, Consumer(plan), "ingest", binding, null, true,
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
                    throw DataContracts.Failure("store_provider_schema_validation", "ingestion-input", origin,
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
        new(scopes.DefaultScopeRef(StoreResourceKinds.Store),
            ResourceAddress.Create(plan.Producer.Namespace, plan.Producer.Kind, plan.Producer.Name));

    private async Task RequireProducerAsync(StoreResource store, AcceptedStructuredIngestion plan, CancellationToken ct)
    {
        if (plan.ProducerRevision is not { } exact)
        {
            _ = StoreProducerRegistry.DemandWrite(store, plan.Producer, plan.EntitySetUid, plan.Materialization);
            if (plan.Producer.Kind is "DataSource" or "Projection")
                throw ProducerChanged();
            return;
        }
        var address = plan.Destination.Address;
        var consumer = Consumer(plan).ConsumerScopeRef;
        await StoreProducerRegistry.RequireProducerAsync(identities, access, exact, consumer, ct);
        for (var attempt = 0; ; attempt++)
        {
            var current = await spaces.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
            if (current.Value.Uid != plan.Destination.Uid) throw ProducerChanged();
            var binding = StoreProducerRegistry.DemandWrite(current.Value, plan.Producer, plan.EntitySetUid, plan.Materialization);
            IReadOnlyList<StoreProducerBinding> producers;
            if (binding is not null)
            {
                var pinned = binding.Configuration.Producer;
                if (pinned == exact) return;
                if (!binding.AutomaticallyReserved || pinned.Uid != exact.Uid || pinned.Generation >= exact.Generation)
                    throw ProducerChanged();
                await StoreProducerRegistry.RequireProducerAsync(identities, access, exact, consumer, ct);
                var adopted = new StoreProducerBinding(binding.Uid, binding.Configuration with { Producer = exact })
                { AutomaticallyReserved = true };
                producers = current.Value.Producers.Select(item => item.Uid == binding.Uid ? adopted : item).ToArray();
            }
            else
            {
                // Detachment requires a new explicit binding, even when the Store is otherwise empty.
                if (current.Value.RequiresExplicitProducerBinding || address.ScopeRef != consumer) throw ProducerChanged();
                producers = [new StoreProducerBinding(Guid.NewGuid(), new(exact,
                    new(plan.Materialization is null ? null : plan.EntitySetUid), new(TimeSpan.FromHours(1), false), plan.Materialization))
                { AutomaticallyReserved = true }];
            }
            try
            {
                await resources.PutExactAsync(address.ScopeRef, current.Value with { Producers = producers }, current.ETag, false, ct);
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 5) { }
        }
    }

    public async Task RecordPublicationAsync(AcceptedStructuredIngestion plan, StoreProducerPublication publication, CancellationToken ct)
    {
        if (plan.ProducerRevision is not { } exact) throw ProducerChanged();
        await RequireWriteAsync(ct);
        await StoreProducerRegistry.RequireProducerAsync(identities, access, exact, Consumer(plan).ConsumerScopeRef, ct);
        var address = plan.Destination.Address;
        for (var attempt = 0; ; attempt++)
        {
            var stored = await spaces.GetAsync(address.ScopeRef, address.Namespace, address.Name, ct);
            var store = stored.Value;
            var binding = StoreProducerRegistry.DemandWrite(store, plan.Producer, plan.EntitySetUid, plan.Materialization);
            if (store.Uid != plan.Destination.Uid || binding is null || binding.Configuration.Producer != plan.ProducerRevision)
                throw ProducerChanged();
            if (StoreProducerPolicy.Latest(binding.Publication, publication) == binding.Publication)
                return;
            try
            {
                var producers = store.Producers.Select(item => item.Uid == binding.Uid
                    ? item with { Publication = publication, Failure = null } : item).ToArray();
                await resources.PutExactAsync(address.ScopeRef, store with { Producers = producers }, stored.ETag, false, ct);
                return;
            }
            catch (ResourceConcurrencyException) when (attempt < 5) { }
        }
    }

    private static StoreException ProducerChanged() =>
        new("store_producer_write_denied", "The admitted producer binding is unavailable or has changed.", 403);

    private async Task RequireWriteAsync(CancellationToken ct)
    {
        if (current.AccessMode != ControlPlaneAccessMode.System)
        {
            await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.RunsExecute, ct);
            await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.ResourcesWrite, ct);
        }
    }

    private static AscModelDefinition Definition(string format, string dialect, string version, JsonElement value) =>
        new(format, dialect, version, AscStructuredEvidence.Digest(value), value);

    private static StoreException Error(string code, string message) => new("structured_ingestion_" + code, message);
}
