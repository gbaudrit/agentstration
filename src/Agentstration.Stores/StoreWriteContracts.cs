using System.Text.Json;

namespace Agentstration.Stores;

public sealed record StoreWriteRequest(string RequestId, Guid ModelRevisionUid, Guid EntitySetUid, string Mode,
    string? ExpectedHead, IReadOnlyList<JsonElement> Records, string? RecordId = null, string? ExpectedRevision = null);

public sealed record StoreWriteReceipt(StoreReference Destination, Guid EntitySetUid, string Mode, string? PreviousHead,
    string PublicationId, string PublicationDigest, int Count, string ModelDigest, string Producer, IReadOnlyList<string> AffectedRecords);

public interface IStoreWriteService
{
    Task<StoreWriteReceipt> WriteAsync(StoreReference destination, StoreWriteRequest request, CancellationToken ct);
}
