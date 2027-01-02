using Agentstration.ResourceManagement;
using Agentstration.Tools;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

public sealed partial class PostgreSqlResourceStore : IStoreToolActivationReceiptStore
{
    async Task<StoredResource<ToolResource>> IStoreToolActivationReceiptStore.ActivateWithReceiptAsync(ToolResource enabled,
        StoreToolActivationProof proof, CancellationToken cancellationToken)
    {
        proof.Validate();
        if (enabled.ScopeRef != proof.Tool.ScopeRef || enabled.Address != proof.Tool.Address || enabled.Uid != proof.ToolUid
            || enabled.Generation != checked(proof.ToolGeneration + 1) || !enabled.Definition.Enabled)
            throw new ResourceConcurrencyException("The Tool activation does not match the approved effect.");
        return (await PutExactCoreAsync(proof.Tool.ScopeRef, enabled, proof.ToolETag, false, null, cancellationToken, proof)).Resource;
    }

    async Task<StoreToolActivationReceipt?> IStoreToolActivationReceiptStore.FindStoreToolActivationAsync(
        StoreToolActivationProof proof, CancellationToken cancellationToken)
    {
        proof.Validate();
        var address = proof.Tool;
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var scope = await RequireScopeAsync(context, address.ScopeRef, cancellationToken);
        await EnsureCanReadAsync(context, scope, cancellationToken);
        var document = await context.Documents.AsNoTracking().Include(value => value.Scope).SingleOrDefaultAsync(value => value.ScopeId == scope.Id
            && value.Namespace == address.Namespace.Value && value.Kind == address.Kind && value.Name == address.Name && value.Uid == proof.ToolUid,
            cancellationToken);
        return document is null || !await CanDiscoverAsync(context, document, cancellationToken) ? null
            : StoreToolActivationReceiptDocument.Read(document.Payload, Deserialize<ToolResource>(document), proof, JsonOptions);
    }
}
