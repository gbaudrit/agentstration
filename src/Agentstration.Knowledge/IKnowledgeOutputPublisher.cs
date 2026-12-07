using Agentstration.Knowledge.Contracts;

namespace Agentstration.Knowledge;

public sealed record KnowledgePublishedOutput(IReadOnlyList<KnowledgeSnapshotArtifact> Artifacts,
    KnowledgePublicationLimitWarning? Warning = null);

public interface IKnowledgeOutputPublisher
{
    Task<KnowledgePublishedOutput> PublishAsync(KnowledgeSourceResource source,
        KnowledgeProjectionResource projection, KnowledgeProjectionManifest manifest,
        IProgress<(int Processed, int Total)>? progress, CancellationToken cancellationToken);
}
