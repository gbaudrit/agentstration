using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.Stores;

public sealed record StoreRelatedIngestionRequest(
    string RequestId, StructuredIngestionDesign Child, StructuredIngestionDesign Parent, string Navigation, JsonElement Data);

public sealed record StoreRelatedPublication(StoreReference Store, Guid ChildSetUid, Guid ParentSetUid,
    string Id, string Digest, string ModelDigest, string InputDigest, int ChildCount, int ParentCount);

public interface IStoreRelatedIngestion
{
    Task<StoreRelatedPublication> PublishAsync(ScopedResourceAddress owner,
        StoreRelatedIngestionRequest request, CancellationToken ct);
}
