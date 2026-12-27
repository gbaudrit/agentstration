using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Asc.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Aep;

public delegate ValueTask<JsonElement> AscAepBusinessOperation(AscAepAuthorizedOperation operation,
    JsonElement arguments, CancellationToken cancellationToken);

/// <summary>Dispatches an exact direct Storage or Store business operation on an authenticated MCP route.</summary>
public sealed class AscAepBusinessOperationServer(AscAepOperationBindings bindings, TimeProvider clock)
{
    public async ValueTask<CallToolResult> CallToolAsync(RequestContext<CallToolRequestParams> request,
        string server, AepStorageOperationUse use, AscAepBusinessOperation execute, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(execute);
        try
        {
            AscValidation.Require(use is AepStorageOperationUse.DirectStorage or AepStorageOperationUse.StoreUse,
                "forbidden", "The requested operation is not a business operation.");
            var bound = await bindings.ResolveCallAsync(request, server, use, cancellationToken);
            var mapping = bound.Mapping;
            var selection = bound.Request.OperationSelection!;
            var args = JsonSerializer.SerializeToElement(request.Params!.Arguments
                ?? new Dictionary<string, JsonElement>(), AepProtocol.JsonOptions);
            CheckPayload(args, mapping.MaximumArgumentBytes, "invalid_request");
            CheckProtectedInputs(selection, mapping.ProtectedInputs, args);
            if (selection.Profile is null)
                DocumentModel.Validate(mapping.Input.Schema, args);
            var remaining = bound.Request.ExpiresAt - clock.GetUtcNow();
            AscValidation.Require(remaining > TimeSpan.Zero, "forbidden", "The Storage operation grant expired.");
            using var timeout = new CancellationTokenSource(remaining, clock);
            using var effect = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
            effect.Token.ThrowIfCancellationRequested();
            var result = await execute(bound, args, effect.Token);
            effect.Token.ThrowIfCancellationRequested();
            CheckPayload(result, mapping.MaximumResultBytes, "invalid_result");
            if (selection.Profile is null)
                DocumentModel.Validate(mapping.Output.Schema, result);
            return new() { StructuredContent = result, IsError = false };
        }
        catch (AscException)
        {
            return Error("The protected Storage operation was refused.");
        }
        catch (OperationCanceledException)
        {
            return Error("The protected Storage operation was cancelled. The outcome may be unknown.");
        }
    }

    private static void CheckProtectedInputs(AepStorageOperationSelection selection,
        IReadOnlyList<AepStorageProtectedInput> protectedInputs, JsonElement args)
    {
        foreach (var input in protectedInputs)
        {
            Guid? expected = input.Role == "target" ? input.Kind switch
            {
                "Storage" when selection.Use == AepStorageOperationUse.DirectStorage => selection.Storage.StorageUid,
                "Store" when selection.Use == AepStorageOperationUse.StoreUse => selection.Target?.StoreUid,
                _ => null
            } : null;
            var value = args;
            foreach (var path in input.InputPath[1..].Split('/'))
            {
                AscValidation.Require(value.ValueKind == JsonValueKind.Object
                    && value.TryGetProperty(path.Replace("~1", "/", StringComparison.Ordinal)
                        .Replace("~0", "~", StringComparison.Ordinal), out value),
                    "forbidden", "The protected operation input is absent.");
            }
            AscValidation.Require(expected is not null && value.ValueKind == JsonValueKind.String
                && value.TryGetGuid(out var uid) && uid == expected, "forbidden", "The protected operation input differs from its grant.");
        }
    }

    private static void CheckPayload(JsonElement input, int maximumBytes, string error)
    {
        AscValidation.Require(input.ValueKind == JsonValueKind.Object
            && Encoding.UTF8.GetByteCount(input.GetRawText()) <= maximumBytes, error,
            "The protected operation payload is invalid or exceeds its bound.");
        AscDocumentValidation.ValidateJson(input);
    }

    private static CallToolResult Error(string message) =>
        new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
}
