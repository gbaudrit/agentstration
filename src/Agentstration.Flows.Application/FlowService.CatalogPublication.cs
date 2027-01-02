using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Resources;

namespace Agentstration.Flows.Application;

internal sealed record FlowCatalogPublicationResult(FlowCatalogPublicationReceipt Receipt, bool Created);

public sealed partial class FlowService
{
    // The Core provisioning adapter enters the authorized context for the exact target Workspace.
    internal async Task<FlowCatalogPublicationResult> CreateCatalogPublicationAsync(ResourceScopeRef owner,
        CreateFlowCommand command, ResourceNamespace resourceNamespace, FlowLocalCatalogEvidence evidence, CancellationToken cancellationToken)
    {
        if (owner.Kind != ResourceScopeKind.Workspace || command.Definition is not DirectFlowDefinition { Target.Version.Length: > 0 } direct
            || command.Graph is not null
            || effectiveGovernanceContext.Current is not null)
            throw new FlowValidationException("flow_catalog_publication_unsupported", "This path creates an editable, inactive direct Flow in the selected Workspace.");

        var id = new FlowId(command.Name, resourceNamespace);
        if (await repository.FindCatalogPublicationAsync(owner, id, command.Version, cancellationToken) is { } existing)
            return await ReplayAsync(existing);

        var definition = PrepareDefinition(owner, command, resourceNamespace);
        if (agentReferences is null)
            throw new FlowValidationException("flow_catalog_target_unresolved", "The Flow publication requires an authorized exact Agent revision.");
        var target = await agentReferences.ResolveCatalogPublicationAsync(owner, id.Namespace, direct.Target, cancellationToken);
        if (target is not
            {
                Kind: FlowTargetKind.Agent, ScopeRef: not null, Namespace: not null, Version.Length: > 0,
                ResourceUid: { } agentUid, RevisionUid: { } revisionUid, DefinitionHash.Length: > 0
            }
            || agentUid == Guid.Empty || revisionUid == Guid.Empty)
            throw new FlowValidationException("flow_catalog_target_unresolved", "The Flow publication requires an authorized exact Agent revision.");
        var publication = await PreparePublicationAsync(definition, releaseNotes: null, cancellationToken, direct with { Target = target });

        FlowCatalogPublicationReceipt receipt;
        try { receipt = await repository.CreateCatalogPublicationAsync(definition, publication, evidence, cancellationToken); }
        catch (FlowConcurrencyException)
        {
            var concurrent = await repository.FindCatalogPublicationAsync(owner, id, command.Version, cancellationToken);
            if (concurrent is null) throw;
            return await ReplayAsync(concurrent);
        }
        await ObserveCreationAsync(definition, receipt.ResourceUid, cancellationToken);
        return new(receipt, true);

        async Task<FlowCatalogPublicationResult> ReplayAsync(FlowCatalogPublicationReceipt stored)
        {
            if (stored.Evidence != evidence)
                throw new FlowValidationException("flow_catalog_publication_conflict", "The selected Flow publication has different catalogue evidence.");
            await VerifyPublicationAsync(stored, cancellationToken);
            return new(stored, false);
        }
    }

    internal async Task<FlowCatalogPublicationReceipt> VerifyCatalogPublicationAsync(
        FlowCatalogPublicationReceipt expected, CancellationToken cancellationToken)
    {
        var receipt = await repository.FindCatalogPublicationAsync(expected.Owner, expected.Flow, expected.PublishedVersion, cancellationToken)
            ?? throw new FlowValidationException("flow_catalog_receipt_missing", "The selected Workspace has no receipt for the exact Flow publication.");
        if (receipt != expected)
            throw new FlowValidationException("flow_catalog_publication_stale", "The retained receipt does not match the selected Flow publication.");
        await VerifyPublicationAsync(receipt, cancellationToken);
        return receipt;
    }

    private async Task VerifyPublicationAsync(FlowCatalogPublicationReceipt receipt, CancellationToken cancellationToken)
    {
        var publication = await repository.GetVersionExactAsync(receipt.Owner, receipt.Flow, receipt.PublishedVersion, cancellationToken);
        if (publication is null || publication.Value.ScopeRef != receipt.Owner || publication.Value.FlowId != receipt.Flow
            || publication.Value.Version != receipt.PublishedVersion || publication.Value.ResourceUid != receipt.ResourceUid
            || publication.ETag != receipt.PublicationETag || publication.Value.DefinitionHash != receipt.DefinitionHash
            || publication.Value.Graph is not null || FlowDefinitionHash.Compute(publication.Value.Definition) != receipt.DefinitionHash)
            throw new FlowValidationException("flow_catalog_publication_stale", "The exact Flow publication recorded in the receipt is unavailable.");
    }
}
