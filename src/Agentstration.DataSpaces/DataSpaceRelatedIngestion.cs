using System.Text.Json;
using Agentstration.Resources;

namespace Agentstration.DataSpaces;

public sealed record DataSpaceRelatedIngestionRequest(
    string RequestId, StructuredIngestionDesign Child, StructuredIngestionDesign Parent, string Navigation, JsonElement Data);

public sealed record DataSpaceRelatedPublication(DataSpaceReference DataSpace, Guid ChildSetUid, Guid ParentSetUid,
    string Id, string Digest, string ModelDigest, string InputDigest, int ChildCount, int ParentCount);

public interface IDataSpaceRelatedIngestion
{
    Task<DataSpaceRelatedPublication> PublishAsync(ScopedResourceAddress owner,
        DataSpaceRelatedIngestionRequest request, CancellationToken ct);
}
