using Agentstration.Resources;

namespace Agentstration.Stores;

public sealed record PublishStoreIngestionToolRequest(string Name, string DisplayName, string Version,
    StructuredIngestionDesign Design, bool RequiresApproval = true);

public interface IStoreIngestionToolPublisher
{
    Task<ResourceReference> PublishAsync(StoreReference destination, PublishStoreIngestionToolRequest request, CancellationToken ct);
}
