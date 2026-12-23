using Agentstration.Knowledge.Contracts;

namespace Agentstration.Knowledge;

public interface IKnowledgeHistoryMaintenance
{
    Task MaintainAsync(ProjectionResource source, CancellationToken cancellationToken);
    Task MaintainAsync(KnowledgeProjectionResource projection, CancellationToken cancellationToken);
}
