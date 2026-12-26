using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;

namespace Agentstration.Asc.Abstractions;

public static class AscDocumentSchemas
{
    public static IReadOnlyList<string> Operations { get; } = ["describe", "get", "put", "delete", "query", "check_model", "ingest", "ingest_related", "follow_related", "write", "prepare", "seal", "inspect", "retire"];
    public static IReadOnlyList<string> NativeOperations { get; } = ["describe_inputs", "ingest_native", "stage_input", "abort_input"];
    public static JsonElement Input(string operation) => operation switch
    {
        "stage_input" => For<AscDocumentInvocation<AscNativeChunk>>(),
        "abort_input" => For<AscDocumentInvocation<AscNativeAbort>>(),
        "ingest_native" => For<AscDocumentInvocation<AscNativeIngest>>(),
        "describe" or "describe_inputs" => For<AscDocumentInvocation<AscDescribeRequest>>(),
        "get" => For<AscDocumentInvocation<AscDocumentGet>>(),
        "put" => For<AscDocumentInvocation<AscDocumentPut>>(),
        "delete" => For<AscDocumentInvocation<AscDocumentDelete>>(),
        "query" => For<AscDocumentInvocation<AscDocumentQuery>>(),
        "check_model" => For<AscDocumentInvocation<AscDescribeRequest>>(),
        "ingest" or "ingest_related" => For<AscDocumentInvocation<AscStructuredIngest>>(),
        "follow_related" => For<AscDocumentInvocation<AscRelatedRead>>(),
        "write" => For<AscDocumentInvocation<AscStoreWrite>>(),
        "prepare" => For<AscDocumentInvocation<AscDocumentPrepare>>(),
        "seal" or "inspect" or "retire" => For<AscDocumentInvocation<AscDocumentPublicationRequest>>(),
        _ => throw new AscException("unsupported_operation", "Unknown document operation.")
    };
    public static JsonElement Output(string operation) => operation switch
    {
        "describe_inputs" => For<AscDocumentReply<AscNativeDescription>>(),
        "stage_input" => For<AscDocumentReply<AscNativeChunkResult>>(),
        "abort_input" => For<AscDocumentReply<AscSessionResult>>(),
        "ingest_native" => For<AscDocumentReply<AscNativeReceipt>>(),
        "describe" => For<AscDocumentReply<AscDocumentDescription>>(),
        "get" or "put" => For<AscDocumentReply<AscDocument>>(),
        "delete" => For<AscDocumentReply<AscDocumentDeleted>>(),
        "query" => For<AscDocumentReply<AscDocumentPage>>(),
        "check_model" => For<AscDocumentReply<AscStructuredCheck>>(),
        "ingest" => For<AscDocumentReply<AscIngestionReceipt>>(),
        "ingest_related" => For<AscDocumentReply<AscRelatedIngestReceipt>>(),
        "follow_related" => For<AscDocumentReply<AscRelatedRecord>>(),
        "write" => For<AscDocumentReply<AscStoreWriteReceipt>>(),
        "prepare" or "seal" or "inspect" or "retire" => For<AscDocumentReply<AscDocumentPublication>>(),
        _ => throw new AscException("unsupported_operation", "Unknown document operation.")
    };
    private static JsonElement For<T>() => JsonSerializer.SerializeToElement(AscContract.JsonOptions.GetJsonSchemaAsNode(typeof(T),
        new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (_, node) =>
            {
                if (node is JsonObject obj && obj.ContainsKey("properties")) obj["additionalProperties"] = false;
                return node;
            }
        }));
}
