using System.Text.Json;
using Agentstration.Asc.Abstractions;
using ModelContextProtocol.Client;

namespace Agentstration.Asc.Client;

/// <summary>Receives an authenticated, operation-bound MCP connection from the host.</summary>
public sealed class AscStoreLifecycleClient(McpClient client, AscStoreLifecycleTarget expectedTarget,
    string expectedConfigurationDigest)
{
    public async Task<AscStoreLifecycleResult> InvokeAsync(string operation, string exactToolName,
        AscStoreLifecycleRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        AscValidation.Require(client.NegotiatedProtocolVersion == AscContract.McpProtocolVersion,
            "incompatible_version", "Unsupported ASC MCP protocol version.");
        AscValidation.Require(AscStoreLifecycle.IsOperation(operation) && exactToolName is { Length: > 0 and <= 128 },
            "unsupported_operation", "A declared Store lifecycle route is required.");
        AscValidation.RequestId(request.RequestId);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var tools = await client.ListToolsAsync(cancellationToken: deadline.Token);
        var matches = tools.Where(tool => tool.Name == exactToolName).Take(2).ToArray();
        AscValidation.Require(matches.Length == 1, "unsupported_operation", "Missing or ambiguous Store lifecycle route.");
        var tool = matches[0].ProtocolTool;
        AscValidation.Require(JsonElement.DeepEquals(tool.InputSchema, AscSchemas.StoreLifecycleInput(operation))
            && tool.OutputSchema is { } output && JsonElement.DeepEquals(output, AscSchemas.StoreLifecycleOutput(operation)),
            "incompatible_schema", "The MCP Tool schemas do not match the Store lifecycle profile.");

        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal) { ["requestId"] = request.RequestId };
        var response = await client.CallToolAsync(exactToolName, arguments, cancellationToken: deadline.Token);
        AscValidation.Require(response.StructuredContent is { ValueKind: JsonValueKind.Object } content
            && content.GetRawText().Length <= 25_000, "invalid_result", "A bounded Store lifecycle reply is required.");
        var wire = response.StructuredContent.Value;
        AscReply<AscStoreLifecycleReceipt> reply;
        try
        {
            reply = AscValidation.Parse<AscReply<AscStoreLifecycleReceipt>>(wire);
        }
        catch (AscException)
        {
            throw new AscException("invalid_result", "The reply does not match the Store lifecycle schema.");
        }
        AscValidation.Require(reply.AscVersion == AscContract.Version && reply.RequestId == request.RequestId
            && (reply.Error is not null) == (response.IsError == true)
            && (reply.Error is null ? reply.Data is not null : reply.Data is null),
            "invalid_result", "Invalid Store lifecycle reply envelope.");
        if (reply.Error is { } error)
        {
            AscValidation.Require(AscValidation.IsProviderDiagnostic(AscProviderFailureKind.Rejected, error.Code, error.Message)
                && error.SessionRef is null, "invalid_result", "Invalid Store lifecycle error.");
            throw new AscException(error.Code, "Store lifecycle request failed.");
        }
        var receipt = reply.Data!;
        AscValidation.Require(receipt.Operation == operation && receipt.Target == expectedTarget
            && receipt.ConfigurationDigest == expectedConfigurationDigest,
            "invalid_result", "The reply differs from the admitted Store lifecycle binding.");
        var result = wire.GetProperty("data").GetProperty("result");
        AscValidation.Require(result.GetProperty("status").ValueKind == JsonValueKind.String
            && (!result.TryGetProperty("removal", out var removal) || removal.ValueKind == JsonValueKind.String),
            "invalid_result", "Lifecycle outcomes must use their wire names.");
        AscStoreLifecycle.ValidateResult(operation, receipt.Result);
        return receipt.Result;
    }
}
