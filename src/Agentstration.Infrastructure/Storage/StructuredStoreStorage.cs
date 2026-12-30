using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.OData;
using Agentstration.Identity.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.OData.Edm;

namespace Agentstration.Infrastructure.Storage;

internal sealed class CsdlStoreModelFormat(AscStructuredIngestionLimits limits) : IStoreModelFormat
{
    public string Format => SchemaFormatIds.CsdlJson;
    public IReadOnlyList<string> EntitySets(SchemaBindingSnapshot model, CancellationToken cancellationToken)
    {
        var parsed = BuiltinCsdlJsonFormatHandler.Parse(model.Content, model.Dialect, cancellationToken, out var edm);
        if (!parsed.IsValid || edm?.EntityContainer is not { } container)
            throw new StoreException("store_model_invalid", "The model requires a valid entity container.");
        return container.Elements.OfType<IEdmEntitySet>().Select(set => set.Name)
            .Order(StringComparer.Ordinal).ToArray();
    }

    public void EnsureAdditive(StoreModelRevision previous, SchemaBindingSnapshot next, CancellationToken ct) =>
        _ = CompareAdditive(previous, next, ct);

    public IReadOnlyList<StoreModelChange> CompareAdditive(StoreModelRevision previous, SchemaBindingSnapshot next, CancellationToken ct)
    {
        var changes = new List<StoreModelChange>();
        try
        {
            foreach (var set in previous.EntitySets)
            {
                ct.ThrowIfCancellationRequested();
                var before = Model(previous.Model, set.Name);
                var after = Model(next, set.Name);
                after.EnsureAdditiveFrom(before);
                Compare(set.Name, "", before.EntitySet.EntityType, after.EntitySet.EntityType, changes, ct);
            }
            return changes;
        }
        catch (AscException exception)
        {
            throw new StoreException("store_model_incompatible", exception.Message, 409);
        }
    }

    private static void Compare(string set, string prefix, IEdmStructuredType before, IEdmStructuredType after,
        List<StoreModelChange> changes, CancellationToken ct)
    {
        foreach (var property in after.StructuralProperties())
        {
            ct.ThrowIfCancellationRequested();
            // Compatibility was checked for the complete model. Retain one extra
            // entry only to indicate that the preview has been truncated.
            if (changes.Count > StoreModelAdoptionPreview.MaximumChanges) return;
            var path = prefix + property.Name;
            if (before.FindProperty(property.Name) is not IEdmStructuralProperty previous)
            {
                changes.Add(new(set, path, true, Default: property.DefaultValueString));
                continue;
            }

            if (!CsdlDocumentModel.HaveSameDefault(previous, property))
                changes.Add(new(set, path, false, previous.DefaultValueString, property.DefaultValueString));
            if (Element(previous.Type) is IEdmComplexType oldType && Element(property.Type) is IEdmComplexType newType)
                Compare(set, path + "/", oldType, newType, changes, ct);
        }

        static IEdmType Element(IEdmTypeReference reference) =>
            reference.IsCollection() ? reference.AsCollection().ElementType().Definition : reference.Definition;
    }

    private CsdlDocumentModel Model(SchemaBindingSnapshot snapshot, string set)
    {
        var definition = new AscModelDefinition(snapshot.Format, snapshot.Dialect!, snapshot.Source?.Version ?? "inline",
            AscStructuredEvidence.Digest(snapshot.Content), snapshot.Content);
        var target = new AscStoreTarget(new string('0', 32), new string('0', 32), new string('0', 32), definition.Digest);
        return new(new AscModelBinding(target, set, definition, null, null, null), limits);
    }
}

internal sealed class StructuredStoreStorage(
    IStorageResolver storages, StorageAscRemoteAdapter remote, ICurrentRequestContext current, AscStructuredIngestionLimits limits,
    StoreProfileManagementService profiles) : IStoreProviderValidation
{
    public async Task CheckAsync(StoreModelTarget target, StorageResolutionContext consumer, CancellationToken cancellationToken)
    {
        var validation = await ExecuteAsync(target, consumer, "check_model", null, null, false,
            (client, token) => client.CheckModelAsync(Guid.NewGuid().ToString("N"), token), cancellationToken);
        if (!validation.Accepted)
            throw new StoreException("store_provider_model_incompatible", "The Storage provider refused this model or entity set.");
    }

    internal async Task<T> ExecuteAsync<T>(
        StoreModelTarget target, StorageResolutionContext consumer, string operation, StructuredIngestionBinding? data,
        AscDocumentPublication? publication, bool publish, Func<AscDocumentClient, CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken, StoreModelRevision? publishedModel = null, string? writeMode = null,
        AscRelatedSetBinding? related = null, string? requiredOperation = null, StoreProducerPublication? producerPublication = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limits.DocumentOperationTimeout);
        try
        {
            var reference = target.Space.Definition.ProfileVersion
                ?? throw new StoreException("store_profile_version_unavailable", "The Store requires an exact profile publication.", 409);
            var profile = await profiles.ResolveAsync(reference, consumer, timeout.Token);
            var operations = profile.Snapshot.Implementation.Operations.Where(item => item.Profile == AscDocuments.Profile)
                .Select(item => item.Operation).ToHashSet(StringComparer.Ordinal);
            if (profile.Snapshot.Storage != target.Space.Definition.Storage
                || !operations.Contains(operation) || requiredOperation is not null && !operations.Contains(requiredOperation))
                throw new StoreException("store_operation_unavailable", "The adopted profile does not authorize this structured operation.", 403);
            var storage = await storages.ResolveAsync(target.Space.Definition.Storage, consumer, timeout.Token);
            var model = target.Revision.Model;
            var matching = storage.Documents?.Structured?.Where(capability => capability.ModelFormat == model.Format
                && capability.ModelDialect == model.Dialect).ToArray();
            if (matching is not { Length: > 0 })
                throw new StoreException("store_provider_model_unsupported", "The Storage provider does not advertise this model dialect.");
            var modelDefinition = new AscModelDefinition(model.Format, model.Dialect!, target.Revision.Version,
                AscStructuredEvidence.Digest(model.Content), model.Content);
            var selectionIdentity = new AscStoreTarget(target.Space.Uid.ToString("N"), target.EntitySet.Uid.ToString("N"),
                target.Revision.Uid.ToString("N"), modelDefinition.Digest);
            var accepted = data is null
                ? new AscModelBinding(selectionIdentity, target.EntitySet.Name, modelDefinition, null, null, null)
                : new AscModelBinding(selectionIdentity, target.EntitySet.Name, modelDefinition,
                    data.Source, data.Mapping, data.Profile, data.Adaptation);
            if (related is not null) accepted = accepted with { RelatedSet = related };
            if (publishedModel is not null)
                accepted = accepted with
                {
                    PublishedModel = new(publishedModel.Model.Format, publishedModel.Model.Dialect!, publishedModel.Version,
                    AscStructuredEvidence.Digest(publishedModel.Model.Content), publishedModel.Model.Content)
                };
            if (writeMode is not null && !matching.Any(capability =>
                    capability.SupportedConstructs.Contains("write-" + writeMode, StringComparer.Ordinal)))
                throw new StoreException("store_write_unsupported", "The provider does not declare the requested write operation.");
            var policy = new AscDocumentPolicy(selectionIdentity.EntitySetId, Get: publication is not null && operations.Contains("get"),
                Query: operations.Contains("query"), Publish: publish, MaximumPageSize: Math.Min(limits.DefaultPageSize, limits.MaximumPageSize),
                MaximumDocumentBytes: limits.MaximumDocumentBytes, MaximumResultBytes: limits.MaximumResultBytes,
                QueryProfiles: matching.Select(c => c.Query.Id).Distinct(StringComparer.Ordinal).ToArray())
            { WriteModes = writeMode is null ? null : [writeMode] };
            if (storage.Envelope.ValueKind == JsonValueKind.Object
                && storage.Envelope.TryGetProperty("documents", out var envelope) && envelope.ValueKind == JsonValueKind.Object)
            {
                var bounded = JsonSerializer.Deserialize<StorageDocumentPolicy>(envelope, AscContract.JsonOptions)
                    ?? throw new StoreException("store_storage_policy_invalid", "The structured Storage limit is invalid.");
                var requested = bounded with
                {
                    MaximumPageSize = envelope.TryGetProperty("maximumPageSize", out _) ? bounded.MaximumPageSize : policy.MaximumPageSize,
                    MaximumDocumentBytes = envelope.TryGetProperty("maximumDocumentBytes", out _) ? bounded.MaximumDocumentBytes : policy.MaximumDocumentBytes,
                    MaximumResultBytes = envelope.TryGetProperty("maximumResultBytes", out _) ? bounded.MaximumResultBytes : policy.MaximumResultBytes,
                    QueryProfiles = bounded.QueryProfiles ?? policy.QueryProfiles
                };
                if (requested.MaximumDocumentBytes > requested.MaximumResultBytes)
                    requested = requested with { MaximumDocumentBytes = requested.MaximumResultBytes };
                policy = limits.BoundPolicy(AscDocumentValidation.Intersect(policy with { MaximumPageSize = limits.MaximumPageSize },
                    StorageDocumentGateway.Map(requested, selectionIdentity.EntitySetId)));
            }
            var selection = new AscDocumentSelection(selectionIdentity.EntitySetId, publication?.Id ?? producerPublication?.Reference)
            { Target = selectionIdentity, PublicationDigest = publication?.Digest ?? producerPublication?.Digest };
            var caller = current.ActorPrincipalId?.ToString("N") ?? (current.AccessMode == ControlPlaneAccessMode.System
                ? "system" : throw new StoreException("store_access_denied", "Authentication is required.", 403));
            var effective = new AscDocumentContext(
                new(storage.Reference.StorageUid.ToString("N"), storage.Type.TypeUid.ToString("N"), storage.Reference.BindingDigest),
                selection, caller, AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new { consumer, policy }, AscContract.JsonOptions)), policy)
            { ModelBinding = accepted };
            return await remote.ExecuteDocumentsAsync(storage, consumer, effective, execute, timeout.Token);
        }
        catch (AscException error)
        {
            throw TranslateProviderError(error);
        }
        catch (HttpRequestException error) when (error.StatusCode is null || (int)error.StatusCode >= 500)
        {
            const string code = "store_provider_unavailable";
            throw new StoreException(code, StoreProviderDiagnostics.Message(code)!, 503);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            const string code = "store_provider_timeout";
            throw new StoreException(code, StoreProviderDiagnostics.Message(code)!, 504);
        }
    }

    internal static StoreException TranslateProviderError(AscException error)
    {
        var isPublic = AscValidation.IsProviderDiagnostic(error.ProviderFailure, error.Code, error.Message);
        if (error.Code is "structured_ingestion_logical_limit" or "structured_ingestion_request_limit" or "structured_ingestion_records_limit"
            or "structured_ingestion_receipt_limit")
        {
            var limitMessage = isPublic ? error.Message : error.Code switch
            {
                "structured_ingestion_records_limit" => "The projected collection exceeds the storage provider's configured record limit.",
                "structured_ingestion_request_limit" => "The ingestion request exceeds the storage provider's configured request size limit.",
                "structured_ingestion_receipt_limit" => "The ingestion receipt exceeds the storage provider's configured size limit.",
                _ => "The logical input exceeds the storage provider's configured size limit."
            };
            return new(error.Code, limitMessage) { IsPublicDiagnostic = isPublic };
        }

        var status = error.Code switch
        {
            "forbidden" => 403,
            "provider_timeout" => 504,
            "provider_unavailable" => 503,
            "provider_stale" => 409,
            _ when isPublic && error.ProviderFailure == AscProviderFailureKind.Timeout => 504,
            _ when isPublic && error.ProviderFailure == AscProviderFailureKind.Unavailable => 503,
            _ when isPublic => 422,
            _ when error.Code.Contains("conflict", StringComparison.Ordinal) => 409,
            _ => 422
        };
        var code = (error.Code.StartsWith("provider_", StringComparison.Ordinal) ? "store_" : "store_provider_") + error.Code;
        var message = isPublic ? error.Message : StoreProviderDiagnostics.Message(code) ?? "The provider refused the structured operation.";
        return new(code, message, status) { IsPublicDiagnostic = isPublic };
    }
}

internal sealed record StructuredIngestionBinding(
    AscModelDefinition Source, AscModelDefinition Mapping, AscProfileReference Profile, AscModelDefinition? Adaptation);
