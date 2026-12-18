using Agentstration.Knowledge.Contracts;

namespace Agentstration.Knowledge;

public interface IKnowledgeHistoryMaintenance
{
    Task MaintainAsync(KnowledgeSourceResource source, CancellationToken cancellationToken);
    Task MaintainAsync(KnowledgeProjectionResource projection, CancellationToken cancellationToken);
}
