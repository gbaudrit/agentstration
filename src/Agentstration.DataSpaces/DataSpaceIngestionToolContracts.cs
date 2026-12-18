using Agentstration.Resources;

namespace Agentstration.DataSpaces;

public sealed record PublishDataSpaceIngestionToolRequest(string Name, string DisplayName, string Version,
    StructuredIngestionDesign Design, bool RequiresApproval = true);

public interface IDataSpaceIngestionToolPublisher
{
    Task<ResourceReference> PublishAsync(DataSpaceReference destination, PublishDataSpaceIngestionToolRequest request, CancellationToken ct);
}
