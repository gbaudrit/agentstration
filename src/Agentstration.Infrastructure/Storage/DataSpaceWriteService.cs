using Agentstration.Asc.Abstractions;
using Agentstration.DataSpaces;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Storage;

internal sealed class DataSpaceWriteService(DataSpaceService spaces, StructuredDataSpaceStorage storage,
    ICurrentRequestContext current, IScopedAuthorizationService scopedAuthorization,
    IResourceScopeOperations scopes, TimeProvider clock)
    : IDataSpaceWriteService
{
    public async Task<DataSpaceWriteReceipt> WriteAsync(DataSpaceReference destination, DataSpaceWriteRequest request, CancellationToken ct)
    {
        if (!AscDataSpaceWriteModes.All.Contains(request.Mode) || request.Records is not { Count: <= 100 })
            throw new DataSpaceException("data_space_write_invalid", "Choose a supported mode and a bounded record collection.");
        var consumer = scopes.DefaultScopeRef(DataSpaceResourceKinds.DataSpace);
        if (destination.Address.ScopeRef != consumer)
            throw new DataSpaceException("data_space_write_owner_required", "Mutable writes require the owning scope.", 403);
        if (current.AccessMode != ControlPlaneAccessMode.System)
        {
            var permission = request.Mode switch
            {
                AscDataSpaceWriteModes.Replace => DataSpacePermissions.ReplaceHead,
                AscDataSpaceWriteModes.Delete => DataSpacePermissions.DeleteRecords,
                AscDataSpaceWriteModes.Update or AscDataSpaceWriteModes.Upsert => DataSpacePermissions.UpdateRecords,
                _ => DataSpacePermissions.Ingest
            };
            await scopedAuthorization.EnsureAsync(permission, consumer, ct);
            if (request.Mode == AscDataSpaceWriteModes.Upsert)
                await scopedAuthorization.EnsureAsync(DataSpacePermissions.Ingest, consumer, ct);
        }
        var target = await spaces.ResolveAsync(destination, request.EntitySetUid, ct);
        var input = new AscDataSpaceWrite(request.RequestId, clock.GetUtcNow().AddMinutes(2), request.Mode,
            request.ExpectedHead, request.Records, request.RecordId, request.ExpectedRevision);
        var result = await storage.ExecuteAsync(target, new(consumer, target.Space.Address), null, null, false,
            (client, token) => client.WriteAsync(input, token), ct, writeMode: request.Mode);
        return new(destination, target.EntitySet.Uid, result.Mode, result.PreviousHead, result.Publication.Id,
            result.Publication.Digest, result.Publication.Count, result.Publication.SchemaDigest,
            result.Producer, result.AffectedRecords);
    }
}
