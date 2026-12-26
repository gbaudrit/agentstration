using System.Diagnostics;
using System.Text.Json;
using Agentstration.Asc.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Storage;

/// <summary>The same governed boundary serves API, Flow, Agent Tools and Knowledge publication.</summary>
public sealed class StorageDocumentGateway(IStorageResolver resolver, StoreService stores, ICurrentRequestContext current,
    IAuthorizationService authorization, StorageAscRemoteAdapter remote, StoreProfileManagementService profiles, ISecurityAuditWriter? audit = null,
    AscStructuredIngestionLimits? ingestionLimits = null) : IStorageDocumentGateway
{
    private readonly AscStructuredIngestionLimits limits = ingestionLimits ?? new();
    private static readonly ActivitySource Activities = new("Agentstration.Storage.Documents");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    public async Task<StorageDocumentDescription> DescribeAsync(StorageDocumentTarget target, CancellationToken ct)
    {
        var (context, collection, policy) = await ResolveAsync(target, "describe", ct);
        var capabilities = context.Documents!;
        var model = AscDocumentValidation.Digest(collection.Schema);
        return new(capabilities, From(policy), capabilities.QueryProfiles.Where(p => policy.QueryProfiles!.Contains(p.Id, StringComparer.Ordinal))
            .Select(p => new StorageQueryProfilePin(p.Id, p.Version, p.Encoding, model)).ToArray(), collection.Schema, model)
        { SchemaSnapshot = collection.SchemaSnapshot };
    }
    public Task<StorageDocumentValue> GetAsync(StorageDocumentTarget target, string id, string? revision, CancellationToken ct) =>
        ExecuteAsync(target, "get", async (client, token) => Value(await client.GetAsync(new(Guid.NewGuid().ToString("N"), id, revision), token)), ct);
    public Task<StorageDocumentValue> PutAsync(StorageDocumentTarget target, StorageDocumentWrite request, CancellationToken ct) =>
        ExecuteAsync(target, "put", async (client, token) => Value(await client.PutAsync(new(request.RequestId, request.NotAfter, request.Id, request.Value, request.ExpectedRevision), token)), ct);
    public Task<StorageDocumentValue> DeleteAsync(StorageDocumentTarget target, StorageDocumentDelete request, CancellationToken ct) =>
        ExecuteAsync(target, "delete", async (client, token) =>
        {
            var result = await client.DeleteAsync(new(request.RequestId, request.NotAfter, request.Id, request.ExpectedRevision), token);
            return new StorageDocumentValue(result.Id, result.Revision, JsonSerializer.SerializeToElement(new { deleted = true }));
        }, ct);
    public Task<StorageDocumentPage> QueryAsync(StorageDocumentTarget target, StorageDocumentQuery request, CancellationToken ct) =>
        ExecuteAsync(target, "query", async (client, token) =>
        {
            var result = await client.QueryAsync(new(request.RequestId, Profile(request.Profile), request.Query, request.PageSize, request.Cursor), token);
            AscValidation.Require(target.DocumentIds is null || result.Documents.All(d => target.DocumentIds.Contains(d.Id, StringComparer.Ordinal)),
                "invalid_result", "The provider returned a document outside the authorized subset.");
            return new StorageDocumentPage(result.Documents.Select(Value).ToArray(), result.Groups, result.Cursor);
        }, ct);
    public Task<StorageDocumentPublicationReference> PrepareAsync(StorageDocumentTarget target, string publicationId,
        IReadOnlyList<StorageDocumentValue> documents, string requestId, DateTimeOffset notAfter, CancellationToken ct) =>
        PrepareCoreAsync(target, publicationId, documents, requestId, notAfter, null, ct);
    public Task<StorageDocumentPublicationReference> PrepareWithProgressAsync(StorageDocumentTarget target, string publicationId,
        IReadOnlyList<StorageDocumentValue> documents, string requestId, DateTimeOffset notAfter,
        IProgress<(int Processed, int Total)> progress, CancellationToken ct) =>
        PrepareCoreAsync(target, publicationId, documents, requestId, notAfter, new DocumentProgress(progress, documents.Count), ct);
    private Task<StorageDocumentPublicationReference> PrepareCoreAsync(StorageDocumentTarget target, string publicationId,
        IReadOnlyList<StorageDocumentValue> documents, string requestId, DateTimeOffset notAfter,
        IProgress<ModelContextProtocol.ProgressNotificationValue>? progress, CancellationToken ct) =>
        ExecuteAsync(target, "prepare", async (client, token) =>
        {
            var publication = await client.PrepareAsync(new(requestId, notAfter, publicationId, documents.Select(d => new AscDocumentInput(d.Id, d.Value)).ToArray()), progress, token);
            var profile = client.Description.QueryProfiles.FirstOrDefault()
                ?? throw new AscException("unsupported_capability", "Structured publication needs an implemented query profile.");
            return new StorageDocumentPublicationReference(target with { Publication = publication.Id }, new(publication.Id, publication.Digest, publication.Count, publication.SchemaDigest),
                new(profile.Reference.Id, profile.Reference.Version, profile.Reference.Encoding, profile.Reference.ModelDigest))
            { SchemaSnapshot = (await DescribeAsync(target, token)).SchemaSnapshot };
        }, ct);
    public Task SealAsync(StorageDocumentPublicationReference reference, CancellationToken ct) => PublicationAsync(reference, "seal", ct);
    public Task ValidatePublicationAsync(StorageDocumentPublicationReference reference, CancellationToken ct) => PublicationAsync(reference, "inspect", ct);
    public Task RetireAsync(StorageDocumentPublicationReference reference, CancellationToken ct) => PublicationAsync(reference, "retire", ct);
    private Task<bool> PublicationAsync(StorageDocumentPublicationReference reference, string operation, CancellationToken ct) =>
        ExecuteAsync(reference.Target, operation, async (client, token) =>
        {
            var request = new AscDocumentPublicationRequest(Guid.NewGuid().ToString("N"), reference.Publication.Id, reference.Publication.Digest);
            var result = operation switch
            {
                "seal" => await client.SealAsync(request, token),
                "retire" => await client.RetireAsync(request, token),
                _ => await client.InspectAsync(request, token)
            };
            AscValidation.Require(result.Id == reference.Publication.Id && result.Digest == reference.Publication.Digest
                && (operation == "retire" || result.SchemaDigest == reference.Publication.SchemaDigest && result.Count == reference.Publication.Count), "integrity_mismatch", "The publication evidence differs.");
            return true;
        }, ct);

    private async Task<T> ExecuteAsync<T>(StorageDocumentTarget target, string operation,
        Func<Agentstration.Asc.Client.AscDocumentClient, CancellationToken, Task<T>> execute, CancellationToken ct)
    {
        using var activity = Activities.StartActivity("storage.documents." + operation);
        activity?.SetTag("storage.uid", target.Storage.StorageUid.ToString("N"));
        activity?.SetTag("collection.uid", target.CollectionUid.ToString("N"));
        activity?.SetTag("workspace.id", target.Consumer.ConsumerScopeRef.Value);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(limits.DocumentOperationTimeout);
        try
        {
            var (context, collection, policy) = await ResolveAsync(target, operation, timeout.Token);
            if (target.DocumentIds is not null)
            {
                if (context.Documents?.DocumentSelection != true || target.Publication is null || operation is not ("query" or "get" or "inspect"))
                    throw new AscException("forbidden", "Document subsets require an exact read-only publication.");
                policy = policy with { DocumentIds = target.DocumentIds, Put = false, Delete = false, Publish = false };
            }
            var subject = current.ActorPrincipalId?.ToString("N") ?? (current.AccessMode == ControlPlaneAccessMode.System ? "system" : throw new AscException("forbidden", "Authentication is required."));
            var effective = new AscDocumentContext(new(context.Reference.StorageUid.ToString("N"), context.Type.TypeUid.ToString("N"), context.Reference.BindingDigest),
                new(target.CollectionUid.ToString("N"), target.Publication), subject,
                AscDocumentValidation.Digest(JsonSerializer.SerializeToElement(new { context.Reference, target.Consumer, policy }, AscContract.JsonOptions)), policy);
            AscDocumentValidation.Policy(policy, limits);
            AscDocumentValidation.Demand(effective, operation);
            var result = await remote.ExecuteDocumentsAsync(context, target.Consumer, effective, execute, timeout.Token, collection);
            if (audit is not null) await audit.WriteAsync(new(SecurityAuditActions.StorageDocumentAccessed,
                WorkspaceId: current.IsInitialized ? current.Current.WorkspaceId : null, ReasonCode: operation), timeout.Token);
            return result;
        }
        catch (AscException ex)
        {
            var isPublic = AscValidation.IsProviderDiagnostic(ex.ProviderFailure, ex.Code, ex.Message);
            var status = ex.Code switch
            {
                "forbidden" => 403,
                "provider_timeout" => 504,
                "provider_unavailable" => 503,
                _ when isPublic && ex.ProviderFailure == AscProviderFailureKind.Timeout => 504,
                _ when isPublic && ex.ProviderFailure == AscProviderFailureKind.Unavailable => 503,
                _ when isPublic => 422,
                _ => ex.Code.Contains("conflict", StringComparison.Ordinal) ? 409 : 422
            };
            var message = isPublic ? ex.Message : "The governed document operation was refused or could not complete.";
            throw new StorageException("storage_documents_" + ex.Code, message, status) { IsPublicDiagnostic = isPublic };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new StorageException("storage_documents_timeout", "The document operation timed out.", 504); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or JsonException)
        { throw new StorageException("storage_documents_unavailable", "The exact document provider is unavailable.", 503); }
    }
    private async Task<(ProtectedStorageContext Context, StoreDocumentCollection Collection, AscDocumentPolicy Policy)> ResolveAsync(
        StorageDocumentTarget target, string operation, CancellationToken ct)
    {
        var binding = await stores.ResolveCollectionAsync(target.Collection, target.Consumer, ct);
        if (binding.Store.Definition.Storage != target.Storage)
            throw new StorageException("store_collection_storage_mismatch", "The collection does not belong to this exact Storage.", 403);
        var exactProfile = binding.Store.Definition.ProfileVersion
            ?? throw new StoreException("store_profile_version_unavailable", "The Store requires an exact profile publication.", 409);
        var profile = await profiles.ResolveAsync(exactProfile, target.Consumer, ct);
        var operations = profile.Snapshot.Implementation.Operations.Where(item => item.Profile == AscDocuments.Profile)
            .Select(item => item.Operation).ToHashSet(StringComparer.Ordinal);
        if (profile.Snapshot.Storage != target.Storage || !operations.Contains(operation)
            || operation == "prepare" && (!operations.Contains("describe") || !operations.Contains("seal")))
            throw new StoreException("store_operation_unavailable", "The adopted profile does not authorize this document operation.", 403);
        var context = await resolver.ResolveAsync(target.Storage, target.Consumer, ct);
        var capability = context.Documents ?? throw new StorageException("storage_documents_unsupported", "This Storage does not support documents.");
        var collection = binding.Collection;
        if (current.AccessMode != ControlPlaneAccessMode.System && operation != "describe")
        {
            await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.RunsExecute, ct);
            await authorization.EnsurePermissionAsync(current.Current, operation is "put" or "prepare" or "seal" or "retire"
                ? AuthorizationPermissions.ResourcesWrite : operation == "delete" ? AuthorizationPermissions.ResourcesDelete : AuthorizationPermissions.ResourcesRead, ct);
        }
        var id = target.CollectionUid.ToString("N");
        var envelope = context.Envelope.Deserialize<StorageDocumentPolicy>(Json)
            ?? throw new StorageException("storage_document_envelope_invalid", "The document profile envelope is invalid.");
        envelope = envelope with { QueryProfiles = envelope.QueryProfiles ?? capability.QueryProfiles.Select(p => p.Id).ToArray() };
        var policy = AscDocumentValidation.Intersect(Map(envelope, id),
            AscDocumentValidation.Intersect(Map(collection.Policy, id), Map(target.Policy with { QueryProfiles = target.Policy.QueryProfiles ?? capability.QueryProfiles.Select(p => p.Id).ToArray() }, id)));
        policy = policy with
        {
            Get = policy.Get && capability.Get && operations.Contains("get"),
            Put = policy.Put && capability.Put && operations.Contains("put"),
            Delete = policy.Delete && capability.Delete && operations.Contains("delete"),
            Query = policy.Query && capability.Query && operations.Contains("query"),
            Publish = policy.Publish && capability.ImmutablePublications
                && (operation != "describe" || operations.Contains("prepare") && operations.Contains("seal")),
            QueryProfiles = policy.QueryProfiles!.Where(p => capability.QueryProfiles.Any(c => c.Id == p)).ToArray()
        };
        if (operation != "describe") policy = policy with
        {
            Get = policy.Get && operation is "get" or "inspect",
            Put = policy.Put && operation == "put",
            Delete = policy.Delete && operation == "delete",
            Query = policy.Query && operation is "query" or "inspect",
            Publish = policy.Publish && operation is "prepare" or "seal" or "retire" or "inspect"
        };
        return (context, collection, limits.BoundPolicy(policy));
    }
    internal sealed class DocumentProgress(IProgress<(int Processed, int Total)> progress, int maximum, bool requireExactTotal = true)
        : IProgress<ModelContextProtocol.ProgressNotificationValue>
    {
        public void Report(ModelContextProtocol.ProgressNotificationValue value)
        {
            if (value.Total is { } total && total >= 0 && total <= maximum && total == Math.Truncate(total)
                && (!requireExactTotal || total == maximum)
                && value.Progress >= 0 && value.Progress <= total && value.Progress == Math.Truncate(value.Progress))
                progress.Report(((int)value.Progress, (int)total));
        }
    }

    internal static AscDocumentPolicy Map(StorageDocumentPolicy p, string id) => new(id, p.Get, p.Put, p.Delete, p.Query, p.Publish,
        p.MaximumPageSize, p.MaximumDocumentBytes, p.MaximumResultBytes, p.QueryProfiles ?? [])
    { WriteModes = p.WriteModes };
    internal static StorageDocumentPolicy From(AscDocumentPolicy p) => new(p.Get, p.Put, p.Delete, p.Query, p.Publish,
        p.MaximumPageSize, p.MaximumDocumentBytes, p.MaximumResultBytes, p.QueryProfiles);
    private static StorageDocumentValue Value(AscDocument d) => new(d.Id, d.Revision, d.Value);
    private static AscQueryProfileReference Profile(StorageQueryProfilePin p) => new(p.Id, p.Version, p.Encoding, p.ModelDigest);
}
