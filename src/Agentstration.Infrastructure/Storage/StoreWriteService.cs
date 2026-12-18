using Agentstration.Asc.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Infrastructure.Storage;

internal sealed class StoreWriteService(StoreService spaces, StructuredStoreStorage storage,
    ICurrentRequestContext current, IAuthorizationService authorization, IResourceScopeOperations scopes, TimeProvider clock)
    : IStoreWriteService
{
    public async Task<StoreWriteReceipt> WriteAsync(StoreReference destination, StoreWriteRequest request, CancellationToken ct)
    {
        if (!AscStoreWriteModes.All.Contains(request.Mode) || request.Records is not { Count: <= 100 })
            throw new StoreException("store_write_invalid", "Choose a supported mode and a bounded record collection.");
        if (current.AccessMode != ControlPlaneAccessMode.System)
        {
            await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.ResourcesWrite, ct);
            await authorization.EnsurePermissionAsync(current.Current, AuthorizationPermissions.RunsExecute, ct);
        }
        var target = await spaces.ResolveAsync(destination, request.EntitySetUid, ct);
        var consumer = scopes.DefaultScopeRef(StoreResourceKinds.Store);
        if (target.Space.ScopeRef != consumer)
            throw new StoreException("store_write_owner_required", "Mutable writes require the owning scope.", 403);
        if (target.Space.Producers.Any(binding => StoreProducerPolicy.Overlaps(binding.Configuration.Scope, new(target.EntitySet.Uid))))
            throw new StoreException("store_producer_scope_reserved", "This write target is reserved by a governed producer.", 403);
        var input = new AscStoreWrite(request.RequestId, clock.GetUtcNow().AddMinutes(2), request.Mode,
            request.ExpectedHead, request.Records, request.RecordId, request.ExpectedRevision);
        var result = await storage.ExecuteAsync(target, new(consumer, target.Space.Address), "write", null, null, false,
            (client, token) => client.WriteAsync(input, token), ct, writeMode: request.Mode);
        return new(destination, target.EntitySet.Uid, result.Mode, result.PreviousHead, result.Publication.Id,
            result.Publication.Digest, result.Publication.Count, result.Publication.SchemaDigest,
            result.Producer, result.AffectedRecords);
    }
}
