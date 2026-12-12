using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Client;
using Agentstration.Asc.OData;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Infrastructure.Storage;

internal sealed class CsdlDataSpaceModelFormat(AscStructuredIngestionLimits limits) : IDataSpaceModelFormat
{
    public string Format => SchemaFormatIds.CsdlJson;
    public IReadOnlyList<string> EntitySets(SchemaBindingSnapshot model, CancellationToken cancellationToken)
    {
        var parsed = BuiltinCsdlJsonFormatHandler.Parse(model.Content, model.Dialect, cancellationToken, out var edm);
        if (!parsed.IsValid || edm?.EntityContainer is not { } container)
            throw new DataSpaceException("data_space_model_invalid", "The model requires a valid entity container.");
        return container.Elements.OfType<Microsoft.OData.Edm.IEdmEntitySet>().Select(set => set.Name)
            .Order(StringComparer.Ordinal).ToArray();
    }

    public void EnsureAdditive(DataSpaceModelRevision previous, SchemaBindingSnapshot next, CancellationToken ct)
    {
        try
        {
            foreach (var set in previous.EntitySets)
            {
                ct.ThrowIfCancellationRequested();
                Model(next, set.Name).EnsureAdditiveFrom(Model(previous.Model, set.Name));
            }
        }
        catch (AscException exception)
        {
            throw new DataSpaceException("data_space_model_incompatible", exception.Message, 409);
        }
    }

    private CsdlDocumentModel Model(SchemaBindingSnapshot snapshot, string set)
    {
        var definition = new AscModelDefinition(snapshot.Format, snapshot.Dialect!, snapshot.Source?.Version ?? "inline",
            AscStructuredEvidence.Digest(snapshot.Content), snapshot.Content);
        var target = new AscDataSpaceTarget(new string('0', 32), new string('0', 32), new string('0', 32), definition.Digest);
        return new(new AscModelBinding(target, set, definition, null, null, null), limits);
    }
}

internal sealed class StructuredDataSpaceStorage(
    IStorageResolver storages, StorageAscRemoteAdapter remote, ICurrentRequestContext current, AscStructuredIngestionLimits limits) : IDataSpaceProviderValidation
{
    public async Task CheckAsync(DataSpaceModelTarget target, StorageResolutionContext consumer, CancellationToken cancellationToken)
    {
        var validation = await ExecuteAsync(target, consumer, null, null, false,
            (client, token) => client.CheckModelAsync(Guid.NewGuid().ToString("N"), token), cancellationToken);
        if (!validation.Accepted)
            throw new DataSpaceException("data_space_provider_model_incompatible", "The Storage provider refused this model or entity set.");
    }

    internal async Task<T> ExecuteAsync<T>(
        DataSpaceModelTarget target, StorageResolutionContext consumer, StructuredIngestionBinding? data,
        AscDocumentPublication? publication, bool publish, Func<AscDocumentClient, CancellationToken, Task<T>> execute,
        CancellationToken cancellationToken, DataSpaceModelRevision? publishedModel = null, string? writeMode = null, AscRelatedSetBinding? related = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limits.DocumentOperationTimeout);
        try
        {
            var storage = await storages.ResolveAsync(target.Space.Definition.Storage, consumer, timeout.Token);
            var model = target.Revision.Model;
            var matching = storage.Documents?.Structured?.Where(capability => capability.ModelFormat == model.Format
                && capability.ModelDialect == model.Dialect).ToArray();
            if (matching is not { Length: > 0 })
                throw new DataSpaceException("data_space_provider_model_unsupported", "The Storage provider does not advertise this model dialect.");
            var modelDefinition = new AscModelDefinition(model.Format, model.Dialect!, target.Revision.Version,
                AscStructuredEvidence.Digest(model.Content), model.Content);
            var selectionIdentity = new AscDataSpaceTarget(target.Space.Uid.ToString("N"), target.EntitySet.Uid.ToString("N"),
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
                throw new DataSpaceException("data_space_write_unsupported", "The provider does not declare the requested write operation.");
            var policy = new AscDocumentPolicy(selectionIdentity.EntitySetId, Get: publication is not null,
                Query: true, Publish: publish, MaximumPageSize: Math.Min(limits.DefaultPageSize, limits.MaximumPageSize),
                MaximumDocumentBytes: limits.MaximumDocumentBytes, MaximumResultBytes: limits.MaximumResultBytes,
                QueryProfiles: matching.Select(c => c.Query.Id).Distinct(StringComparer.Ordinal).ToArray())
            { WriteModes = writeMode is null ? null : [writeMode] };
            if (storage.Envelope.ValueKind == JsonValueKind.Object
                && storage.Envelope.TryGetProperty("documents", out var envelope) && envelope.ValueKind == JsonValueKind.Object)
            {
                var bounded = JsonSerializer.Deserialize<StorageDocumentPolicy>(envelope, AscContract.JsonOptions)
                    ?? throw new DataSpaceException("data_space_storage_policy_invalid", "The structured Storage limit is invalid.");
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
            var selection = new AscDocumentSelection(selectionIdentity.EntitySetId, publication?.Id)
            { Target = selectionIdentity, PublicationDigest = publication?.Digest };
            var caller = current.ActorPrincipalId?.ToString("N") ?? (current.AccessMode == ControlPlaneAccessMode.System
                ? "system" : throw new DataSpaceException("data_space_access_denied", "Authentication is required.", 403));
            var effective = new AscDocumentContext(
                new(storage.Reference.StorageUid.ToString("N"), storage.Type.TypeUid.ToString("N"), storage.Reference.BindingDigest),
                selection, caller, AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new { consumer, policy }, AscContract.JsonOptions)), policy)
            { ModelBinding = accepted };
            var legacyTarget = new StorageDocumentTarget(storage.Reference, consumer, target.EntitySet.Uid, new(), publication?.Id);
            return await remote.ExecuteDocumentsAsync(storage, legacyTarget, effective, execute, timeout.Token);
        }
        catch (AscException ex) when (ex.Code is "structured_ingestion_logical_limit" or "structured_ingestion_request_limit"
            or "structured_ingestion_records_limit" or "structured_ingestion_receipt_limit")
        {
            var diagnostic = AscValidation.IsProviderDiagnostic(ex.ProviderFailure, ex.Code, ex.Message);
            var message = diagnostic ? ex.Message : ex.Code switch
            {
                "structured_ingestion_records_limit" => "The projected collection exceeds the storage provider's configured record limit.",
                "structured_ingestion_request_limit" => "The ingestion request exceeds the storage provider's configured request size limit.",
                "structured_ingestion_receipt_limit" => "The ingestion receipt exceeds the storage provider's configured size limit.",
                _ => "The logical input exceeds the storage provider's configured size limit."
            };
            throw new DataSpaceException(ex.Code, message) { IsPublicDiagnostic = diagnostic };
        }
        catch (AscException ex)
        {
            var isPublic = AscValidation.IsProviderDiagnostic(ex.ProviderFailure, ex.Code, ex.Message);
            var status = ex.Code switch
            {
                "forbidden" => 403,
                "provider_timeout" => 504,
                "provider_unavailable" => 503,
                "provider_stale" => 409,
                _ when isPublic && ex.ProviderFailure == AscProviderFailureKind.Timeout => 504,
                _ when isPublic && ex.ProviderFailure == AscProviderFailureKind.Unavailable => 503,
                _ when isPublic => 422,
                _ when ex.Code.Contains("conflict", StringComparison.Ordinal) => 409,
                _ => 422
            };
            var code = (ex.Code.StartsWith("provider_", StringComparison.Ordinal) ? "data_space_" : "data_space_provider_") + ex.Code;
            var message = isPublic ? ex.Message : DataSpaceProviderDiagnostics.Message(code) ?? "The provider refused the structured operation.";
            throw new DataSpaceException(code, message, status) { IsPublicDiagnostic = isPublic };
        }
        catch (HttpRequestException error) when (error.StatusCode is null || (int)error.StatusCode >= 500)
        {
            const string code = "data_space_provider_unavailable";
            throw new DataSpaceException(code, DataSpaceProviderDiagnostics.Message(code)!, 503);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            const string code = "data_space_provider_timeout";
            throw new DataSpaceException(code, DataSpaceProviderDiagnostics.Message(code)!, 504);
        }
    }
}

internal sealed record StructuredIngestionBinding(
    AscModelDefinition Source, AscModelDefinition Mapping, AscProfileReference Profile, AscModelDefinition? Adaptation);
