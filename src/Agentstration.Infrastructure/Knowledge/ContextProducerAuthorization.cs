using System.Security.Cryptography;
using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Knowledge;

internal static class ContextProducerAuthorization
{
    // A refresh may advance a publication. It cannot change which producers supplied the admitted context.
    internal static string Digest(IEnumerable<StoreProducerBinding> bindings) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            bindings.OrderBy(item => item.Uid).Select(item => new { item.Uid, item.Configuration }), JsonSerializerOptions.Web)));

    internal static async Task RequireAsync(StoreProducerRegistry registry, IReadOnlyList<StoreProducerBinding> bindings,
        string? expected, ResourceScopeRef consumer, CancellationToken ct)
    {
        if (expected is null || expected != Digest(bindings))
            throw new StoreException("store_producer_unavailable", "The admitted producer bindings have changed.", 403);
        foreach (var binding in bindings)
            await registry.RequireProducerAsync(binding.Configuration.Producer, consumer, ct);
    }
}
