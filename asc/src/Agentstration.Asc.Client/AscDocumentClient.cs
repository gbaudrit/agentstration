using System.Text.Json;
using Agentstration.Asc.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;

namespace Agentstration.Asc.Client;

/// <summary>Owns no transport and never automatically retries mutations.</summary>
public sealed partial class AscDocumentClient
{
    private readonly McpClient transport;
    private readonly string prefix;
    private readonly AscStructuredIngestionLimits limits;
    private bool NativeMappings { get; init; }
    public AscDocumentDescription Description { get; }
    private AscDocumentClient(McpClient transport, string prefix, AscDocumentDescription description, AscStructuredIngestionLimits limits)
    {
        this.transport = transport;
        this.prefix = prefix;
        Description = description;
        this.limits = limits;
    }

    public static Task<AscDocumentClient> ConnectAsync(McpClient transport, string prefix,
        AscStoreRef store, AscDocumentSelection selection, CancellationToken ct = default) =>
        ConnectAsync(transport, prefix, store, selection, new AscStructuredIngestionLimits(), ct);

    public static Task<AscDocumentClient> ConnectAsync(McpClient transport, string prefix,
        AscStoreRef store, AscDocumentSelection selection, int maximumIngestionReceiptBytes, CancellationToken ct) =>
        ConnectAsync(transport, prefix, store, selection,
            new AscStructuredIngestionLimits { MaximumIngestionReceiptBytes = maximumIngestionReceiptBytes }, ct);

    public static async Task<AscDocumentClient> ConnectAsync(McpClient transport, string prefix,
        AscStoreRef store, AscDocumentSelection selection, AscStructuredIngestionLimits limits, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        AscStructuredEvidence.ValidateSelection(selection);
        AscValidation.Require(transport.NegotiatedProtocolVersion == AscContract.McpProtocolVersion,
            "incompatible_version", "Unsupported ASC MCP protocol version.");
        var tools = await transport.ListToolsAsync(cancellationToken: ct);
        AscValidation.Require(tools.Count <= 1024 && tools.Select(t => t.Name).Distinct(StringComparer.Ordinal).Count() == tools.Count,
            "incompatible_schema", "The document tool catalog contains duplicate mappings or exceeds its bound.");
        var native = tools.Any(t => t.Name == prefix + "_describe_inputs");
        foreach (var operation in AscDocumentSchemas.Operations.Concat(native ? AscDocumentSchemas.NativeOperations : []))
        {
            var tool = tools.SingleOrDefault(t => t.Name == prefix + "_" + operation)
                ?? throw new AscException("incompatible_schema", "A document mapping is missing.");
            AscValidation.Require(JsonElement.DeepEquals(tool.ProtocolTool.InputSchema, AscDocumentSchemas.Input(operation))
                && tool.ProtocolTool.OutputSchema is { } schema && JsonElement.DeepEquals(schema, AscDocumentSchemas.Output(operation)),
                "incompatible_schema", "The document mapping differs from its canonical schema.");
        }
        var description = await InvokeAsync<AscDocumentDescription>(transport, prefix, "describe", store, selection,
            new AscDescribeRequest(Guid.NewGuid().ToString("N")), limits, limits.MaximumResultBytes, ct);
        AscValidation.Require(description.AscVersion == AscContract.Version && description.Profile == AscDocuments.Profile,
            "incompatible_version", "The document profile is incompatible.");
        AscValidation.Require(description.Store == store && description.Selection == selection,
            "forbidden", "The provider changed the selected target.");
        AscDocumentValidation.Policy(description.Policy, limits);
        AscValidation.Require(description.Policy.Collection == selection.Collection, "invalid_result", "The provider changed the collection policy.");
        AscValidation.Require(description.SchemaDigest == (selection.Target is null ? AscDocumentValidation.Digest(description.DocumentSchema) : AscStructuredEvidence.Digest(description.DocumentSchema))
            && description.QueryProfiles.Count <= 8
            && description.QueryProfiles.All(p => p.Reference.ModelDigest == description.SchemaDigest),
            "invalid_result", "Invalid model/schema evidence.");
        AscValidation.Require(selection.Target is null ? description.Structured is null : description.Structured is { } structured
            && structured.Target == selection.Target && structured.Capabilities is { Count: <= 32 },
            "invalid_result", "The provider changed the structured target or capabilities.");
        return new(transport, prefix, description with { Policy = limits.BoundPolicy(description.Policy) }, limits) { NativeMappings = native };
    }
    public async Task<AscRelatedRecord> FollowRelatedAsync(AscRelatedRead request, CancellationToken ct = default)
    {
        var result = await CallAsync<AscRelatedRecord>("follow_related", request, ct);
        var target = Description.Selection.Target;
        AscValidation.Require(target is not null && result.Target == (target with { EntitySetId = result.Target.EntitySetId })
            && result.Target.EntitySetId != target.EntitySetId
            && result.PublicationId == Description.Selection.Publication && result.PublicationDigest == Description.Selection.PublicationDigest,
            "invalid_result", "The provider changed the related target or retained publication.");
        Check(result.Record);
        return result;
    }

    public async Task<AscRelatedIngestReceipt> IngestRelatedAsync(AscStructuredIngest request, CancellationToken ct = default)
    {
        AscValidation.Require(Description.Structured?.Capabilities.Any(capability =>
            capability.SupportedConstructs.Contains("required-reference", StringComparer.Ordinal)) == true,
            "unsupported_capability", "The provider does not offer related publication.");
        var result = await CallAsync<AscRelatedIngestReceipt>("ingest_related", request, ct);
        AscValidation.Require(result.ChildTarget == Description.Selection.Target
            && result.ParentTarget == (result.ChildTarget with { EntitySetId = result.ParentTarget.EntitySetId })
            && result.ParentTarget.EntitySetId != result.ChildTarget.EntitySetId
            && result.ChildPublication.Id == request.PublicationId && result.ParentPublication.Id == request.PublicationId
            && result.ChildPublication.Digest == result.ParentPublication.Digest
            && AscStructuredEvidence.IsDigest(result.ChildPublication.Digest)
            && result.Members.Count == result.ChildPublication.Count + result.ParentPublication.Count,
            "invalid_result", "The provider changed related publication evidence.");
        return result;
    }

    public async Task<AscStoreWriteReceipt> WriteAsync(AscStoreWrite request, CancellationToken ct = default)
    {
        AscValidation.Require(Description.Structured?.WriteModes?.Contains(request.Mode, StringComparer.Ordinal) == true,
            "unsupported_capability", "The selected target does not offer this write operation.");
        var receipt = await CallAsync<AscStoreWriteReceipt>("write", request, ct);
        AscValidation.Require(receipt.Target == Description.Selection.Target && receipt.Mode == request.Mode
            && receipt.Publication.SchemaDigest == Description.SchemaDigest && AscStructuredEvidence.IsDigest(receipt.Publication.Digest)
            && receipt.AffectedRecords is { } && receipt.AffectedRecords.Count <= limits.MaximumRecordsPerWrite, "invalid_result", "The provider changed write evidence.");
        return receipt;
    }

    public Task<AscDocument> GetAsync(AscDocumentGet request, CancellationToken ct = default) => CallAsync<AscDocument>("get", request, ct);
    public Task<AscDocument> PutAsync(AscDocumentPut request, CancellationToken ct = default) => CallAsync<AscDocument>("put", request, ct);
    public Task<AscDocumentDeleted> DeleteAsync(AscDocumentDelete request, CancellationToken ct = default) => CallAsync<AscDocumentDeleted>("delete", request, ct);
    public Task<AscDocumentPage> QueryAsync(AscDocumentQuery request, CancellationToken ct = default) => CallAsync<AscDocumentPage>("query", request, ct);
    public async Task<AscStructuredCheck> CheckModelAsync(string requestId, CancellationToken ct = default)
    {
        var result = await CallAsync<AscStructuredCheck>("check_model", new AscDescribeRequest(requestId), ct);
        AscValidation.Require(result.ModelDigest == Description.Selection.Target?.ModelDigest && result.Diagnostics is { Count: <= 32 }
            && result.Diagnostics.All(message => message is { Length: > 0 and <= 256 }),
            "invalid_result", "The provider changed the model check evidence.");
        return result;
    }

    public Task<AscIngestionReceipt> IngestAsync(AscStructuredIngest request, CancellationToken ct = default) =>
        IngestAsync(request, null, null, ct);
    public async Task<AscIngestionReceipt> IngestAsync(AscStructuredIngest request, string? expectedLogicalDigest,
        IProgress<ProgressNotificationValue>? progress, CancellationToken ct)
    {
        var receipt = await CallAsync<AscIngestionReceipt>("ingest", request, ct, progress);
        ValidateReceipt(receipt, request.PublicationId, request.Input, expectedLogicalDigest ?? AscStructuredEvidence.Digest(request.LogicalData));
        return receipt;
    }

    private void ValidateReceipt(AscIngestionReceipt receipt, string publicationId, AscInputEvidence input, string? expectedLogicalDigest)
    {
        AscValidation.Require(receipt.Target is not null && receipt.Target == Description.Selection.Target && receipt.Input == input
            && AscStructuredEvidence.IsDigest(receipt.LogicalDigest) && (expectedLogicalDigest is null || receipt.LogicalDigest == expectedLogicalDigest)
            && AscStructuredEvidence.IsDigest(receipt.SourceDigest) && AscStructuredEvidence.IsDigest(receipt.MappingDigest)
            && receipt.Publication is { } publication && publication.Id == publicationId
            && publication.SchemaDigest == receipt.Target.ModelDigest && AscStructuredEvidence.IsDigest(publication.Digest)
            && publication.Contract == AscDocuments.PublicationContract
            && receipt.Members is { } members && members.Count == publication.Count
            && members.Select(member => member.RecordId).Distinct(StringComparer.Ordinal).Count() == members.Count
            && members.All(member => member.EntitySetId == receipt.Target.EntitySetId && AscStructuredEvidence.IsDigest(member.ContentDigest)),
            "invalid_result", "The provider changed the accepted target or ingestion evidence.");
    }

    public Task<AscDocumentPublication> PrepareAsync(AscDocumentPrepare request, CancellationToken ct = default) => PrepareAsync(request, null, ct);
    public Task<AscDocumentPublication> PrepareAsync(AscDocumentPrepare request, IProgress<ProgressNotificationValue>? progress, CancellationToken ct) =>
        CallAsync<AscDocumentPublication>("prepare", request, ct, progress);
    public Task<AscDocumentPublication> SealAsync(AscDocumentPublicationRequest request, CancellationToken ct = default) => CallAsync<AscDocumentPublication>("seal", request, ct);
    public Task<AscDocumentPublication> InspectAsync(AscDocumentPublicationRequest request, CancellationToken ct = default) => CallAsync<AscDocumentPublication>("inspect", request, ct);
    public Task<AscDocumentPublication> RetireAsync(AscDocumentPublicationRequest request, CancellationToken ct = default) => CallAsync<AscDocumentPublication>("retire", request, ct);
    private async Task<T> CallAsync<T>(string operation, object request, CancellationToken ct,
        IProgress<ProgressNotificationValue>? progress = null)
    {
        var result = await InvokeAsync<T>(transport, prefix, operation, Description.Store, Description.Selection, request,
            limits, Description.Policy.MaximumResultBytes, ct, progress);
        if (result is AscDocument document)
        {
            var expectedId = request switch { AscDocumentGet get => get.Id, AscDocumentPut put => put.Id, _ => null };
            Check(document);
            AscValidation.Require(document.Id == expectedId && (request is not AscDocumentGet { Revision: { } revision } || document.Revision == revision),
                "invalid_result", "The provider changed the exact document identity/revision.");
        }
        if (result is AscDocumentPage page && request is AscDocumentQuery query)
        {
            AscValidation.Require(page.Documents.Count <= query.PageSize && page.Groups.Count <= query.PageSize
                && (page.Documents.Count == 0 || page.Groups.Count == 0)
                && page.Documents.Select(d => d.Id).Distinct(StringComparer.Ordinal).Count() == page.Documents.Count
                && (page.Cursor is null || page.Cursor.Length > 0 && page.Cursor.Length <= limits.MaximumCursorCharacters), "invalid_result", "The provider exceeded the page contract.");
            foreach (var item in page.Documents) Check(item);
        }
        if (result is AscDocumentDeleted deleted && request is AscDocumentDelete removal)
            AscValidation.Require(deleted.Id == removal.Id && deleted.Revision == removal.ExpectedRevision, "invalid_result", "The provider changed deletion evidence.");
        if (result is AscDocumentPublication publication)
        {
            var expected = request switch { AscDocumentPrepare prepare => prepare.PublicationId, AscDocumentPublicationRequest operationRequest => operationRequest.PublicationId, _ => null };
            AscValidation.Require(publication.Id == expected && publication.Count >= 0
                && (request is not AscDocumentPrepare prepareRequest || publication.Count == prepareRequest.Documents.Count)
                && publication.Digest is { Length: 64 }
                && (Description.Structured is not null ? publication.Digest == Description.Selection.PublicationDigest : publication.SchemaDigest == Description.SchemaDigest)
                && publication.Contract == AscDocuments.PublicationContract,
                "invalid_result", "The provider changed immutable publication evidence.");
        }
        return result;
    }
    private void Check(AscDocument document)
    {
        try { AscDocumentValidation.Identity(document.Id); AscDocumentValidation.Identity(document.Revision); AscDocumentValidation.Document(document.Value, Description.Policy.MaximumDocumentBytes, limits); }
        catch (AscException) { throw new AscException("invalid_result", "The provider returned an invalid document."); }
    }
    private static async Task<T> InvokeAsync<T>(McpClient transport, string prefix, string operation,
        AscStoreRef store, AscDocumentSelection selection, object request, AscStructuredIngestionLimits limits,
        int maximumResultBytes, CancellationToken ct, IProgress<ProgressNotificationValue>? progress = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limits.DocumentOperationTimeout);
        var args = JsonSerializer.SerializeToElement(request, AscContract.JsonOptions);
        var wire = JsonSerializer.SerializeToElement(new AscDocumentInvocation<JsonElement>(store, selection, args), AscContract.JsonOptions);
        var ingestion = operation is "ingest" or "ingest_native";
        var options = ingestion ? new RequestOptions { Meta = new() { [AscDocuments.IngestionReceiptLimitMetadata] = limits.MaximumIngestionReceiptBytes } } : null;
        var result = await transport.CallToolAsync(prefix + "_" + operation,
            wire.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value), progress, options, timeout.Token);
        AscValidation.Require(result.StructuredContent is { ValueKind: JsonValueKind.Object }, "invalid_result", "Structured document results are required.");
        var raw = result.StructuredContent.Value;
        var maximumReplyBytes = result.IsError == true ? limits.MaximumResultBytes
            : ingestion ? limits.MaximumIngestionReceiptBytes : maximumResultBytes;
        AscValidation.Require(System.Text.Encoding.UTF8.GetByteCount(raw.GetRawText()) <= maximumReplyBytes, "invalid_result", "Oversized document result.");
        var reply = AscValidation.Parse<AscDocumentReply<T>>(raw);
        AscValidation.Require(reply.AscVersion == AscContract.Version && reply.RequestId == args.GetProperty("requestId").GetString()
            && (reply.Error is not null) == (result.IsError == true)
            && (reply.Error is null ? reply.Data is not null : reply.Data is null), "invalid_result", "Invalid document result envelope.");
        if (reply.Error is { } error)
        {
            AscValidation.Require(error.Code is { Length: > 0 and <= 128 } && error.Message is { Length: > 0 and <= 1024 }, "invalid_result", "Invalid error.");
            var violation = error.Code == "schema_validation" && error.SchemaViolation?.IsValid() == true
                ? error.SchemaViolation : null;
            AscValidation.Require(error.ProviderFailure is null || AscValidation.IsProviderDiagnostic(error.ProviderFailure, error.Code, error.Message),
                "invalid_result", "Invalid public provider diagnostic.");
            throw new AscException(error.Code, error.Message) { SchemaViolation = violation, ProviderFailure = error.ProviderFailure };
        }
        return reply.Data!;
    }
}
