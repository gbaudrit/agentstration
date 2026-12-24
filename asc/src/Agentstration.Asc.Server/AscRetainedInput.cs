using Agentstration.Asc.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Asc.Server;

public sealed partial class AscMcpServer
{
    internal async ValueTask<ReadOnlyMemory<byte>> ReadRetainedAsync(RequestContext<CallToolRequestParams> call,
        string subject, AscRetainedInput input, int length, CancellationToken ct)
    {
        AscValidation.Store(input.Store);
        AscValidation.Key(input.Key);
        AscValidation.RequestId(input.Version);
        var (provider, context) = await AuthorizeAsync();
        var reference = references.Open(input.Reference, "object", context);
        AscValidation.Require(reference.Version == input.Version && reference.Key == input.Key,
            "invalid_reference", "A matching versioned object reference is required.");
        var capabilities = provider.Transfers;
        AscValidation.Require(length <= capabilities.MaximumObjectBytes && (length <= context.Policy.MaxReadBytes || capabilities.ProgressiveRead),
            "limit_exceeded", "The retained input exceeds the authorized transfer bounds.");
        await using var reader = await provider.OpenReadAsync(context, input.Key, input.Version, reference.ETag, null, ct);
        ValidateIdentity(context, reader.Item, input.Key, input.Version);
        AscValidation.Require((reference.ETag is null || reader.Item.ETag == reference.ETag) && reader.Offset == 0
            && reader.Length == length && reader.Item.Length == length, "integrity_mismatch", "The retained object or extent changed.");
        ct.ThrowIfCancellationRequested();
        var bytes = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            ct.ThrowIfCancellationRequested();
            var count = await reader.Content.ReadAsync(bytes.AsMemory(offset, Math.Min(length - offset, context.Policy.MaxReadBytes)), ct);
            AscValidation.Require(count > 0, "integrity_mismatch", "The retained input ended early.");
            offset += count;
        }
        AscValidation.Require(reader.Item.Sha256 is null || reader.Item.Sha256 == AscValidation.Digest(bytes),
            "integrity_mismatch", "The retained input differs from its stored digest.");
        // Recheck the live grant and the reference lease after the potentially long read.
        var (_, current) = await AuthorizeAsync();
        _ = references.Open(input.Reference, "object", current);
        return bytes;

        async ValueTask<(IAscObjectReader Provider, AscAccessContext Grant)> AuthorizeAsync()
        {
            var binding = resolveBinding is null ? bindings.GetValueOrDefault(input.Store) : await resolveBinding(call, input.Store, ct);
            AscValidation.Require(binding is not null && binding.Store == input.Store, "forbidden", "Unavailable retained content store.");
            var grant = Effective(binding, await binding.Authorize(call, ct));
            AscValidation.Require(grant.Subject == subject && grant.Policy.CanRead, "forbidden", "Retained input read refused.");
            return (binding.Provider, grant);
        }
    }
}
