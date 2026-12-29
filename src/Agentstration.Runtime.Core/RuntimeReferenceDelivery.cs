using System.Buffers;
using System.Text;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Runtime.Core;

public interface IRuntimeFlowReferenceReadAuthorization
{
    // Execute the returned scope opener in the caller's async context after authorizing the persisted Run.
    Task<Func<IDisposable>?> AuthorizeAsync(ResourceScopeRef scope, string runId, Guid recipient, CancellationToken cancellationToken);
}

public interface IRuntimeReferenceReadTransport
{
    bool IsConfigured { get; }

    Task<string?> ResolveAsync(ResourceScopeRef scope, RuntimeAssignmentTargetKind targetKind, string rootRunId,
        Guid recipient, string handle, CancellationToken cancellationToken);
}

/// <summary>Renders ordinary references into a recipient-specific response copy.</summary>
public sealed class RuntimeReferenceDelivery(RuntimeReferenceRegistry registry, IRuntimeWorkerAssignmentStore assignments,
    IRuntimeReferenceReadTransport? transport = null)
{
    public const string UnavailableValue = "[unavailable]";

    public static bool MayContainMarker(string serialized) => serialized.Contains("[[", StringComparison.Ordinal)
        || serialized.Contains("\\u005B", StringComparison.OrdinalIgnoreCase);

    public RuntimeReferenceOutputReader Open(ResourceScopeRef scope, RuntimeAssignmentTargetKind targetKind, string rootRunId,
        Guid issuer, Guid recipient, Func<CancellationToken, ValueTask> authorizeRead, bool requireResolution = false)
    {
        return new RuntimeReferenceOutputReader((alias, token) => ResolveAsync(alias, false, token),
            strictSyntax: requireResolution, requireResolution: requireResolution,
            resolveDocument: (alias, token) => ResolveAsync(alias, true, token));

        async Task<string?> ResolveAsync(string alias, bool document, CancellationToken cancellationToken)
        {
            if (issuer != recipient) return null;
            await authorizeRead(cancellationToken);
            if (transport?.IsConfigured == true)
            {
                var handle = document ? $"[[d:{alias}]]" : $"[[v:{alias}]]";
                return await transport.ResolveAsync(scope, targetKind, rootRunId, recipient, handle, cancellationToken);
            }
            var stored = await assignments.GetByTargetExactAsync(scope, targetKind, rootRunId, cancellationToken);
            if (stored is null) return null;
            try
            {
                var run = new RuntimeReferenceRun(scope, rootRunId, stored.Value.Id, issuer, stored.Value.TransientPayloads);
                return document
                    ? await registry.ResolveDocumentAsync(run, alias, recipient, null, cancellationToken)
                    : await registry.ResolveAsync(run, alias, cancellationToken);
            }
            catch (RuntimeGovernedOperationException failure) when (failure.Code == "reference_unavailable")
            {
                return null;
            }
        }
    }

    public Task<JsonElement> RenderJsonAsync(JsonElement input, ResourceScopeRef scope,
        RuntimeAssignmentTargetKind targetKind, string rootRunId, Guid issuer, Guid recipient,
        Func<CancellationToken, ValueTask> authorizeRead, CancellationToken cancellationToken) =>
        RenderAsync(input, scope, targetKind, rootRunId, issuer, recipient, authorizeRead, false, cancellationToken);

    // The finalizer checked the fully resolved value against the authored contract. A mask is a different
    // value and may violate it. Withhold the entire copy if even one reference is no longer available.
    public async Task<JsonElement?> RenderContractAsync(JsonElement input, ResourceScopeRef scope,
        RuntimeAssignmentTargetKind targetKind, string rootRunId, Guid issuer, Guid recipient,
        Func<CancellationToken, ValueTask> authorizeRead, CancellationToken cancellationToken)
    {
        try
        {
            return await RenderAsync(input, scope, targetKind, rootRunId, issuer, recipient, authorizeRead, true, cancellationToken);
        }
        catch (RuntimeGovernedOperationException failure) when (failure.Code is "reference_output_unavailable" or "invalid_reference_marker")
        {
            return null;
        }
    }

    private async Task<JsonElement> RenderAsync(JsonElement input, ResourceScopeRef scope,
        RuntimeAssignmentTargetKind targetKind, string rootRunId, Guid issuer, Guid recipient,
        Func<CancellationToken, ValueTask> authorizeRead, bool requireResolution, CancellationToken cancellationToken)
    {
        if (!MayContainMarker(input.GetRawText())) return input;
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        await WriteAsync(input);
        writer.Flush();
        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();

        async Task WriteAsync(JsonElement value)
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var item in value.EnumerateObject())
                    {
                        writer.WritePropertyName(item.Name);
                        await WriteAsync(item.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in value.EnumerateArray())
                        await WriteAsync(item);
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String:
                    var text = value.GetString()!;
                    var reader = Open(scope, targetKind, rootRunId, issuer, recipient, authorizeRead, requireResolution);
                    writer.WriteStringValue(await reader.ReadAsync(text, final: true, cancellationToken));
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        }
    }
}

public sealed class RuntimeReferenceOutputReader(Func<string, CancellationToken, Task<string?>> resolve,
    bool strictSyntax = false, bool requireResolution = false, bool acceptReferences = true,
    Func<string, CancellationToken, Task<string?>>? resolveDocument = null)
{
    private readonly RuntimeReferenceStream stream = new();
    private bool failed;

    public async Task<string> ReadAsync(string delta, bool final, CancellationToken cancellationToken)
    {
        if (failed) return "";
        var rendered = new StringBuilder(delta.Length);
        try
        {
            foreach (var item in stream.Read(delta, final))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Kind is null)
                    rendered.Append(item.Text);
                else
                {
                    var resolver = item.Kind switch
                    {
                        RuntimeReferenceKind.Value => resolve,
                        RuntimeReferenceKind.Document => resolveDocument,
                        _ => null
                    };
                    var value = acceptReferences && resolver is not null ? await resolver(item.Text, cancellationToken) : null;
                    if (value is null && requireResolution)
                        throw new RuntimeGovernedOperationException("reference_output_unavailable", "A result reference cannot be delivered.");
                    rendered.Append(value ?? RuntimeReferenceDelivery.UnavailableValue);
                }
            }
        }
        catch (RuntimeGovernedOperationException exception) when (!strictSyntax && exception.Code == "invalid_reference_marker")
        {
            failed = true;
            rendered.Append(RuntimeReferenceDelivery.UnavailableValue);
        }
        return rendered.ToString();
    }
}
