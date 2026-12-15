using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge;

public sealed partial class KnowledgeProjectionService
{
    private long publicationSweep = -1;

    private async Task RecoverProducerPublicationAsync(StoredResource<KnowledgeProjectionResource> stored,
        RequestContext caller, CancellationToken ct)
    {
        await authorization.EnsurePermissionAsync(caller, AuthorizationPermissions.RunsExecute, ct);
        var delivered = await AuthorizeDeliveryAsync(stored, caller, KnowledgeOperationalRead.AdministrativeScope(requestContext), ct);
        var projection = delivered.Value;
        if (projection.OutputLifecycleState is not null || projection.SnapshotName is null) return;
        var snapshot = await InWorkspaceAsync(() => store.GetExactAsync<KnowledgeSnapshotResource>(
            new(projection.ScopeRef!.Value, projection.Namespace, KnowledgeResourceKinds.KnowledgeSnapshot, projection.SnapshotName), ct));
        if (snapshot is not null)
            await RecordProducerPublicationAsync(stored, snapshot.Value, ct);
    }

    private async Task<StoredResource<KnowledgeProjectionResource>> RecordProducerPublicationAsync(
        StoredResource<KnowledgeProjectionResource> stored, KnowledgeSnapshotResource snapshot, CancellationToken ct)
    {
        var projection = stored.Value;
        if (projection.State != KnowledgeProjectionState.Succeeded || !projection.ProducerPublicationPending
            || projection.StructuredOutput is not { ProducerRevision: { } producer } plan || ingestion is null
            || producer.Uid != projection.KnowledgeSourceUid || producer.Generation != projection.KnowledgeSourceGeneration
            || snapshot.ProjectionUid != projection.Uid || snapshot.ProjectionId != projection.Name
            || snapshot.Name != projection.SnapshotName || snapshot.ScopeRef != projection.ScopeRef
            || snapshot.Namespace != projection.Namespace || snapshot.KnowledgeSourceUid != producer.Uid)
            throw Error("projection_destination_mismatch", "The publication does not belong to this completed Projection.");

        var receipts = new List<StoreProducerReceipt>();
        foreach (var artifact in snapshot.Artifacts)
        {
            if (artifact.Content?.Store is not { } target || target.StoreUid != plan.Destination.Uid
                || target.Address != plan.Destination.Address || target.ModelRevisionUid != plan.Destination.ModelRevisionUid
                || target.EntitySetUid != plan.EntitySetUid)
                throw Error("projection_destination_mismatch", "The publication does not belong to the admitted Store destination.");
            var receipt = new StoreProducerReceipt(target.PublicationId, target.PublicationDigest);
            if (!receipts.Contains(receipt)) receipts.Add(receipt);
        }
        if (receipts.Count == 0)
            throw Error("projection_publication_missing", "The completed Projection has no publication receipts.");

        var acquired = projection.Inputs.Count == 0 ? projection.CreatedAt : projection.Inputs.Min(input => input.AcquiredAt);
        var publication = new StoreProducerPublication(projection.Uid, receipts[0].Reference, receipts[0].Digest,
            acquired, snapshot.PublishedAt)
        { AdditionalReceipts = receipts.Skip(1).ToArray() };
        // Both writes are replayable. Recovery reads the same immutable Snapshot and never
        // reruns a Flow or reseals an artifact to repair an interrupted head update.
        await ingestion.RecordPublicationAsync(plan, publication, ct);
        return await InWorkspaceAsync(() => store.PutExactAsync(projection.ScopeRef!.Value, projection with
        {
            Generation = checked(projection.Generation + 1),
            ProducerPublicationPending = false
        }, stored.ETag, false, ct));
    }
}
