using System.Text.Json;

namespace Agentstration.DataSpaces;

public sealed record DataSpaceWriteRequest(string RequestId, Guid ModelRevisionUid, Guid EntitySetUid, string Mode,
    string? ExpectedHead, IReadOnlyList<JsonElement> Records, string? RecordId = null, string? ExpectedRevision = null);

public sealed record DataSpaceWriteReceipt(DataSpaceReference Destination, Guid EntitySetUid, string Mode, string? PreviousHead,
    string PublicationId, string PublicationDigest, int Count, string ModelDigest, string Producer, IReadOnlyList<string> AffectedRecords);

public interface IDataSpaceWriteService
{
    Task<DataSpaceWriteReceipt> WriteAsync(DataSpaceReference destination, DataSpaceWriteRequest request, CancellationToken ct);
}
