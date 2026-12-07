using Agentstration.Knowledge.Contracts;

namespace Agentstration.Knowledge;

public interface IKnowledgeOutputPublisher
{
    Task<IReadOnlyList<KnowledgeSnapshotArtifact>> PublishAsync(KnowledgeSourceResource source,
        KnowledgeProjectionResource projection, KnowledgeProjectionManifest manifest, CancellationToken cancellationToken);

    Task<IReadOnlyList<KnowledgeSnapshotArtifact>> PublishWithProgressAsync(KnowledgeSourceResource source,
        KnowledgeProjectionResource projection, KnowledgeProjectionManifest manifest,
        IProgress<(int Processed, int Total)>? progress, CancellationToken token) =>
        PublishAsync(source, projection, manifest, token);
}
