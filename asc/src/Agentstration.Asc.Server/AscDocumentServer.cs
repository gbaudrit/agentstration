using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Server;

public delegate ValueTask<AscDocumentContext> AscDocumentAuthorize(RequestContext<CallToolRequestParams> request, CancellationToken ct);
public sealed record AscDocumentBinding(AscStoreRef Store, AscDocumentPolicy Policy, IAscDocumentProvider Provider, AscDocumentAuthorize Authorize)
{
    public AscMcpServer? RetainedInputs { get; init; }
    public IReadOnlyList<AscNativeAdapter>? NativeInputs { get; init; }
    public AscModelBinding? ModelBinding { get; init; }
}

/// <summary>Separate operation group preserves the exact closed asc.content/1 contract.</summary>
public sealed partial class AscDocumentServer(
    Func<RequestContext<CallToolRequestParams>, AscStoreRef, AscDocumentSelection, CancellationToken, ValueTask<AscDocumentBinding>> resolve,
    TimeProvider clock, string prefix = "ascdoc", AscStructuredIngestionLimits? ingestionLimits = null)
{
    private readonly AscStructuredIngestionLimits limits = ingestionLimits ?? new();
    private readonly byte[] cursorKey = RandomNumberGenerator.GetBytes(32);
    private sealed record Cursor(string Authority, string Position, DateTimeOffset Expires);

    public ValueTask<ListToolsResult> ListToolsAsync(RequestContext<ListToolsRequestParams> request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(new ListToolsResult
        {
            Tools = AscDocumentSchemas.Operations.Concat(EnableNativeIngestion ? AscDocumentSchemas.NativeOperations : []).Select(op => new Tool
            {
                Name = prefix + "_" + op,
                Description = "Governed ASC document " + op + "; select an authorized logical collection.",
                InputSchema = AscDocumentSchemas.Input(op),
                OutputSchema = AscDocumentSchemas.Output(op)
            }).ToList()
        });
    }

    public async ValueTask<CallToolResult> CallToolAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        var id = "unknown";
        try
        {
            var parameters = request.Params ?? throw new AscException("invalid_request", "Missing request.");
            var wire = JsonSerializer.SerializeToElement(parameters.Arguments);
            var call = AscValidation.Parse<AscDocumentInvocation<JsonElement>>(wire);
            var requestId = call.Arguments.GetProperty("requestId").GetString()
                ?? throw new AscException("invalid_request", "A request identity is required.");
            AscValidation.RequestId(requestId);
            id = requestId;
            var isSingleIngestion = parameters.Name == prefix + "_ingest" || parameters.Name == prefix + "_ingest_native";
            var isIngestion = isSingleIngestion || parameters.Name == prefix + "_ingest_related";
            var isPrepare = parameters.Name == prefix + "_prepare";
            var maximumRequestBytes = isIngestion || isPrepare ? limits.MaximumIngestionRequestBytes : limits.MaximumRequestBytes;
            AscValidation.Require(System.Text.Encoding.UTF8.GetByteCount(wire.GetRawText()) <= maximumRequestBytes,
                isIngestion || isPrepare ? "structured_ingestion_request_limit" : "limit_exceeded", "Request exceeds its configured wire limit.");
            AscValidation.Store(call.Store);
            AscStructuredEvidence.ValidateSelection(call.Selection);
            AscDocumentValidation.Identity(call.Selection.Collection);
            if (call.Selection.Publication is { } publication) AscDocumentValidation.Identity(publication);
            if (isPrepare) AscDocumentValidation.ValidatePublicationInvocation(wire, limits);
            else if (isSingleIngestion) AscDocumentValidation.ValidateIngestionInvocation(wire, limits);
            else AscDocumentValidation.ValidateJson(wire, limits);
            AscValidation.Require(parameters.Name.StartsWith(prefix + "_", StringComparison.Ordinal), "unsupported_operation", "Unknown mapping.");
            var operation = parameters.Name[(prefix.Length + 1)..];
            var native = EnableNativeIngestion && AscDocumentSchemas.NativeOperations.Contains(operation, StringComparer.Ordinal);
            AscValidation.Require(native || AscDocumentSchemas.Operations.Contains(operation, StringComparer.Ordinal), "unsupported_operation", "Unknown mapping.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(limits.DocumentOperationTimeout);
            var binding = await resolve(request, call.Store, call.Selection, timeout.Token);
            var grant = await binding.Authorize(request, timeout.Token);
            AscValidation.Require(binding.Store == call.Store && grant.Store == call.Store && grant.Selection == call.Selection,
                "forbidden", "The authorized target differs from the request.");
            var context = grant with
            {
                Policy = limits.BoundPolicy(AscDocumentValidation.Intersect(binding.Policy, grant.Policy)),
                ModelBinding = binding.ModelBinding,
                ReportPublicationProgress = (isPrepare || isSingleIngestion) && parameters.ProgressToken is { } progressToken
                    ? (processed, total, token) => request.Server.NotifyProgressAsync(new()
                    { ProgressToken = progressToken, Progress = new() { Progress = processed, Total = total } }, token) : null
            };
            if (context.Selection.Target is not null)
                AscStructuredEvidence.ValidateBinding(binding.ModelBinding!, context.Selection, limits);
            if (context.ModelBinding?.PublishedModel is not null)
                AscValidation.Require(operation is "describe" or "query" or "inspect", "forbidden", "An effective historical model is read-only.");
            AscDocumentValidation.Policy(context.Policy, limits);
            AscDocumentValidation.Demand(context, native ? "ingest" : operation);
            // A native binding must verify original bytes itself. Caller-asserted logical evidence cannot bypass it.
            AscValidation.Require(operation != "ingest" || binding.NativeInputs is null,
                "unsupported_capability", "The binding requires negotiated native input.");
            AscValidation.Require(context.Policy.DocumentIds is null || binding.Provider is IAscDocumentSubsetProvider,
                "unsupported_capability", "The provider does not implement governed document subsets.");
            var maximumReplyBytes = isSingleIngestion ? EffectiveReceiptLimit(parameters.Meta) : context.Policy.MaximumResultBytes;
            var result = native
                ? await ExecuteNativeAsync(request, binding, context, operation, call.Arguments, maximumReplyBytes, timeout.Token)
                : await ExecuteAsync(binding.Provider, context, operation, call.Arguments, maximumReplyBytes, timeout.Token);
            var reply = Reply(id, result);
            var receivedBytes = JsonSerializer.SerializeToUtf8Bytes(reply.StructuredContent).Length;
            if (receivedBytes > maximumReplyBytes)
                throw new AscException("limit_exceeded", FormattableString.Invariant(
                    $"ASC {operation} result: received {receivedBytes} bytes; the effective result limit is {maximumReplyBytes} bytes."))
                { ProviderFailure = AscProviderFailureKind.Rejected };
            return reply;
        }
        catch (AscException ex)
        {
            var violation = ex.Code == "schema_validation" && ex.SchemaViolation?.IsValid() == true
                ? ex.SchemaViolation : null;
            if (ex.ProviderFailure is not null && !AscValidation.IsProviderDiagnostic(ex.ProviderFailure, ex.Code, ex.Message))
                return Reply(id, error: new("provider_failure", "The provider returned an invalid diagnostic."));
            return Reply(id, error: new(ex.Code, ex.Message, violation) { ProviderFailure = ex.ProviderFailure });
        }
        catch (OverflowException) { return Reply(id, error: new("numeric_overflow", "The numeric result exceeds the supported decimal domain.")); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return Reply(id, error: new("provider_timeout", "The provider did not complete the operation within its execution window.")); }
        catch (OperationCanceledException) { return Reply(id, error: new("cancelled", "The operation was cancelled; mutations require exact original replay.")); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return Reply(id, error: new("invalid_request", "The document request or result is invalid.")); }
        catch (Exception error)
        {
            System.Diagnostics.Activity.Current?.SetTag("error.type", error.GetType().FullName);
            return Reply(id, error: new("provider_failure", "The document provider failed unexpectedly. Inspect the provider trace."));
        }
    }

    private int EffectiveReceiptLimit(JsonObject? metadata)
    {
        if (metadata is null || !metadata.TryGetPropertyValue(AscDocuments.IngestionReceiptLimitMetadata, out var value))
            return limits.MaximumIngestionReceiptBytes;
        if (value is not JsonValue json || !json.TryGetValue<int>(out var requested) || requested < 1)
            throw new AscException("invalid_request", "The requested ingestion receipt limit must be a positive byte count.");
        return Math.Min(limits.MaximumIngestionReceiptBytes, requested);
    }

    private async ValueTask<object> ExecuteAsync(IAscDocumentProvider provider, AscDocumentContext context, string operation,
        JsonElement args, int maximumReplyBytes, CancellationToken ct)
    {
        switch (operation)
        {
            case "describe":
                _ = AscValidation.Parse<AscDescribeRequest>(args);
                return new AscDocumentDescription(AscContract.Version, AscDocuments.Profile, context.Store, context.Selection,
                    provider.ProviderId, provider.ProviderVersion, context.Policy,
                    provider.QueryProfiles.Where(p => context.Policy.QueryProfiles!.Contains(p.Reference.Id, StringComparer.Ordinal)).ToArray(),
                    provider.DocumentSchema, context.Selection.Target is null ? AscDocumentValidation.Digest(provider.DocumentSchema)
                        : AscStructuredEvidence.Digest(provider.DocumentSchema), provider is IAscDocumentPublisher,
                    provider.ConfigurationSchema)
                {
                    Structured = context.Selection.Target is { } target && provider is IAscStructuredMaterializer structured
                        ? new(target, structured.StructuredCapabilities)
                        {
                            WriteModes = provider is IAscStoreWriter writer && context.Policy.WriteModes is { } granted
                                ? writer.WriteModes.Intersect(granted, StringComparer.Ordinal).ToArray() : null
                        } : null
                };
            case "check_model":
                _ = AscValidation.Parse<AscDescribeRequest>(args);
                var modelCheck = await Materializer(provider).CheckModelAsync(context, ct);
                AscValidation.Require(modelCheck is not null && modelCheck.ModelDigest == context.Selection.Target!.ModelDigest
                    && modelCheck.Diagnostics is { Count: <= 32 } && modelCheck.Diagnostics.All(d => d is { Length: > 0 and <= 256 }),
                    "invalid_result", "The model check changed the accepted target or returned excessive diagnostics.");
                return modelCheck;
            case "write":
                var write = AscValidation.Parse<AscStoreWrite>(args);
                AscValidation.Require(context.Policy.WriteModes!.Contains(write.Mode, StringComparer.Ordinal),
                    "forbidden", "This Store write operation is not authorized.");
                AscValidation.Require(provider is IAscStoreWriter && ((IAscStoreWriter)provider).WriteModes.Contains(write.Mode, StringComparer.Ordinal),
                    "unsupported_capability", "The provider does not implement this write operation.");
                AscValidation.RequestId(write.RequestId);
                AscValidation.Deadline(write.NotAfter, clock, limits.DocumentRequestValidity);
                AscValidation.Require(write.Records is { } && write.Records.Count <= limits.MaximumRecordsPerWrite, "limit_exceeded", "The write contains too many records.");
                foreach (var record in write.Records) AscDocumentValidation.Document(record, context.Policy.MaximumDocumentBytes, limits);
                var receipt = await ((IAscStoreWriter)provider).WriteAsync(context, write, ct);
                AscValidation.Require(receipt.Target == context.Selection.Target && receipt.Mode == write.Mode
                    && receipt.Producer == context.Subject && receipt.Publication.SchemaDigest == context.Selection.Target!.ModelDigest
                    && AscStructuredEvidence.IsDigest(receipt.Publication.Digest) && receipt.AffectedRecords is { } && receipt.AffectedRecords.Count <= limits.MaximumRecordsPerWrite,
                    "invalid_result", "The provider returned inconsistent write evidence.");
                return receipt;
            case "follow_related":
                var follow = AscValidation.Parse<AscRelatedRead>(args);
                AscDocumentValidation.Identity(follow.RecordId);
                await VerifyPublicationAsync(provider, context, ct);
                var reader = provider as IAscRelatedPublications
                    ?? throw new AscException("unsupported_capability", "The provider cannot navigate this relation.");
                var relation = context.ModelBinding!.RelatedSet!;
                var parent = await reader.FollowRelatedAsync(context, follow, ct);
                AscValidation.Require(parent.Target == (context.Selection.Target! with { EntitySetId = relation.EntitySetId })
                    && parent.PublicationId == context.Selection.Publication && parent.PublicationDigest == context.Selection.PublicationDigest
                    && parent.Record.Value.ValueKind == JsonValueKind.Object
                    && parent.Record.Value.EnumerateObject().All(field => relation.ParentReadProperties!.Contains(field.Name, StringComparer.Ordinal)),
                    "invalid_result", "The provider changed the authorized navigation projection.");
                _ = Check(parent.Record, context);
                return parent;
            case "ingest_related":
                var related = provider as IAscRelatedPublications
                    ?? throw new AscException("unsupported_capability", "The provider cannot publish related sets.");
                var relatedInput = AscValidation.Parse<AscStructuredIngest>(args);
                CheckLogicalInputSize(relatedInput.LogicalData);
                AscValidation.Deadline(relatedInput.NotAfter, clock, limits.DocumentRequestValidity);
                AscDocumentValidation.Identity(relatedInput.PublicationId);
                var group = await related.PublishRelatedAsync(context, relatedInput, ct);
                AscValidation.Require(group.ChildTarget == context.Selection.Target
                    && group.ParentTarget == (group.ChildTarget with { EntitySetId = context.ModelBinding!.RelatedSet!.EntitySetId })
                    && group.ChildPublication.Id == relatedInput.PublicationId && group.ParentPublication.Id == relatedInput.PublicationId
                    && group.ChildPublication.Digest == group.ParentPublication.Digest
                    && AscStructuredEvidence.IsDigest(group.ChildPublication.Digest)
                    && group.ChildPublication.SchemaDigest == group.ChildTarget.ModelDigest && group.ParentPublication.SchemaDigest == group.ParentTarget.ModelDigest
                    && group.ChildPublication.Count >= 0 && group.ChildPublication.Count <= limits.MaximumRecordsPerPublication
                    && group.ParentPublication.Count >= 0 && group.ParentPublication.Count <= limits.MaximumRecordsPerPublication
                    && group.Members is { } && group.Members.Count == (long)group.ChildPublication.Count + group.ParentPublication.Count,
                    "invalid_result", "The related publication proof does not match the accepted sets.");
                return group;
            case "ingest":
                AscValidation.Require(context.ModelBinding?.RelatedSet is null, "invalid_request", "Use atomic related publication for this binding.");
                return await IngestAsync(provider, context, AscValidation.Parse<AscStructuredIngest>(args), maximumReplyBytes, ct);
            case "get":
                await VerifyPublicationAsync(provider, context, ct);
                var get = AscValidation.Parse<AscDocumentGet>(args);
                AscValidation.Require(context.Policy.DocumentIds is null || context.Policy.DocumentIds.Contains(get.Id, StringComparer.Ordinal), "forbidden", "Document is outside the authorized selection."); AscDocumentValidation.Identity(get.Id);
                return Check(await provider.GetAsync(context, get, ct), context, get.Id, get.Revision);
            case "put":
                var put = AscValidation.Parse<AscDocumentPut>(args); AscDocumentValidation.Identity(put.Id);
                AscValidation.Deadline(put.NotAfter, clock, limits.DocumentRequestValidity); AscDocumentValidation.Document(put.Value, context.Policy.MaximumDocumentBytes, limits);
                return Check(await provider.PutAsync(context, put, ct), context, put.Id);
            case "delete":
                var delete = AscValidation.Parse<AscDocumentDelete>(args); AscDocumentValidation.Identity(delete.Id);
                AscDocumentValidation.Identity(delete.ExpectedRevision); AscValidation.Deadline(delete.NotAfter, clock, limits.DocumentRequestValidity);
                var deleted = await provider.DeleteAsync(context, delete, ct);
                AscValidation.Require(deleted.Id == delete.Id && deleted.Revision == delete.ExpectedRevision, "invalid_result", "Invalid deletion receipt.");
                return deleted;
            case "query":
                var query = AscValidation.Parse<AscDocumentQuery>(args);
                AscValidation.Require(context.Policy.QueryProfiles!.Contains(query.Profile.Id, StringComparer.Ordinal)
                    && provider.QueryProfiles.Any(p => p.Reference == query.Profile), "unsupported_capability", "This exact query profile/model is not available.");
                AscValidation.Require(query.PageSize > 0 && query.PageSize <= context.Policy.MaximumPageSize,
                    "limit_exceeded", "The page size exceeds its effective bound.");
                var authority = AscStructuredEvidence.Digest(JsonSerializer.SerializeToElement(new
                {
                    context.Store,
                    context.Selection,
                    context.Subject,
                    context.AuthorizationRevision,
                    context.Policy,
                    PublishedModel = context.ModelBinding?.PublishedModel?.Digest,
                    query.Profile,
                    query.Query,
                    query.PageSize
                }, AscContract.JsonOptions));
                var position = query.Cursor is null ? null : Open(query.Cursor, authority);
                await VerifyPublicationAsync(provider, context, ct);
                var page = await provider.QueryAsync(context, query, position, ct);
                AscValidation.Require(page.Documents.Count + page.Groups.Count <= query.PageSize
                    && (page.Position is null || page.Documents.Count + page.Groups.Count > 0), "invalid_result", "Invalid query page.");
                foreach (var document in page.Documents) Check(document, context);
                return new AscDocumentPage(page.Documents, page.Groups, page.Position is null ? null : Seal(authority, page.Position));
            case "prepare":
                var prepare = AscValidation.Parse<AscDocumentPrepare>(args);
                AscDocumentValidation.Identity(prepare.PublicationId); AscValidation.Deadline(prepare.NotAfter, clock, limits.DocumentRequestValidity);
                AscValidation.Require(context.Selection.Target is null, "unsupported_operation", "Adopted targets require model-driven ingestion.");
                AscValidation.Require(prepare.IngestionDigest is null && prepare.Documents is not null,
                    "invalid_request", "Publication requires documents and cannot claim model-driven ingestion evidence.");
                long logicalBytes = 0;
                foreach (var document in prepare.Documents)
                {
                    ct.ThrowIfCancellationRequested();
                    AscDocumentValidation.Identity(document.Id);
                    AscDocumentValidation.Document(document.Value, context.Policy.MaximumDocumentBytes, limits);
                    logicalBytes += System.Text.Encoding.UTF8.GetByteCount(document.Value.GetRawText());
                    AscValidation.Require(logicalBytes <= limits.MaximumLogicalBytes, "structured_ingestion_logical_limit",
                        "ASC prepare: document values exceed the configured logical byte limit.");
                }
                return await Publisher(provider).PrepareAsync(context, prepare, ct);
            default:
                var publication = AscValidation.Parse<AscDocumentPublicationRequest>(args);
                AscDocumentValidation.Identity(publication.PublicationId);
                AscDocumentValidation.Publication(context, publication.PublicationId);
                AscValidation.Require(context.Selection.PublicationDigest is null || context.Selection.PublicationDigest == publication.Digest,
                    "invalid_reference", "The operation must use the exact retained publication fingerprint.");
                if (operation == "seal") return await Publisher(provider).SealAsync(context, publication, ct);
                if (operation == "inspect") return await Publisher(provider).InspectAsync(context, publication, ct);
                await Publisher(provider).RetireAsync(context, publication, ct);
                return new AscDocumentPublication(publication.PublicationId, publication.Digest, 0, AscDocumentValidation.Digest(provider.DocumentSchema));
        }
    }

    private static IAscDocumentPublisher Publisher(IAscDocumentProvider provider) => provider as IAscDocumentPublisher
        ?? throw new AscException("unsupported_capability", "This provider does not implement immutable publications.");
    private AscDocument Check(AscDocument value, AscDocumentContext context, string? id = null, string? revision = null)
    {
        AscDocumentValidation.Identity(value.Id); AscDocumentValidation.Identity(value.Revision);
        AscDocumentValidation.Document(value.Value, context.Policy.MaximumDocumentBytes, limits);
        AscValidation.Require((id is null || value.Id == id) && (revision is null || value.Revision == revision), "invalid_result", "The provider changed document identity.");
        return value;
    }
    private string Seal(string authority, string position)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Cursor(authority, position, clock.GetUtcNow().Add(limits.DocumentCursorLifetime)), AscContract.JsonOptions);
        var result = Convert.ToBase64String(bytes) + "." + Convert.ToBase64String(HMACSHA256.HashData(cursorKey, bytes));
        AscValidation.Require(result.Length <= limits.MaximumCursorCharacters, "limit_exceeded", "The continuation exceeds its bound.");
        return result;
    }
    private string Open(string token, string authority)
    {
        try
        {
            AscValidation.Require(token.Length <= limits.MaximumCursorCharacters, "invalid_reference", "Invalid continuation.");
            var parts = token.Split('.');
            AscValidation.Require(parts.Length == 2, "invalid_reference", "Invalid continuation.");
            var bytes = Convert.FromBase64String(parts[0]);
            AscValidation.Require(CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(parts[1]), HMACSHA256.HashData(cursorKey, bytes)),
                "invalid_reference", "Invalid continuation.");
            var cursor = JsonSerializer.Deserialize<Cursor>(bytes, AscContract.JsonOptions)!;
            AscValidation.Require(cursor.Authority == authority && cursor.Expires > clock.GetUtcNow(), "invalid_reference", "Continuation context or lifetime differs.");
            return cursor.Position;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or NullReferenceException)
        { throw new AscException("invalid_reference", "Invalid continuation."); }
    }
    private static JsonElement SerializeReply(string requestId, object? data, AscDocumentError? error = null) =>
        JsonSerializer.SerializeToElement(new AscDocumentReply<object>(AscContract.Version, requestId, data, error), AscContract.JsonOptions);

    private static CallToolResult Reply(string requestId, object? data = null, AscDocumentError? error = null)
    {
        var json = SerializeReply(requestId, data, error);
        return new() { IsError = error is not null, StructuredContent = json, Content = [new TextContentBlock { Text = json.GetRawText() }] };
    }
}
