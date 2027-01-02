using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Storage;
using Agentstration.Stores;
using NativeGraph = Agentstration.ResourceGraph.ResourceGraph;

namespace Agentstration.Web.Hosting;

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapCompositionPreview> PreviewStoreProfilePublicationAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        var request = options.PublishStoreProfile!;
        if (planStoreProfiles is null || planGovernance is null || request.Definition.ScopeRef != ResourceScopeRef.Instance
            || request.Definition.Kind != StoreProfileKinds.Definition || request.DefinitionUid == Guid.Empty
            || selection.Target is not null || selection.Composition is not null || selection.Profiles.Count != 0
            || selection.Source is not null || selection.Variant is not null || selection.Applications is { Count: > 0 }
            || selection.Bindings is { Count: > 0 } || selection.Inputs is { Count: > 0 } || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_store_profile_publication_selection_invalid");

        using var system = scopes.PushSystem();
        StoreProfilePublicationProof proof;
        try
        {
            var draft = await planStoreProfiles.GetAsync(request.Definition.ScopeRef, request.Definition.Namespace, request.Definition.Name, cancellationToken);
            if (draft.Value.Uid != request.DefinitionUid || draft.Value.Governance.IsManaged)
                throw new DeclarativeBootstrapException("bootstrap_store_profile_publication_draft_changed");
            proof = await planStoreProfiles.PreviewPublicationAsync(request.Definition, request.Version, cancellationToken);
            if (proof.DefinitionUid != draft.Value.Uid || proof.DefinitionGeneration != draft.Value.Generation || proof.DefinitionETag != draft.ETag)
                throw new DeclarativeBootstrapException("bootstrap_store_profile_publication_draft_changed");
        }
        catch (Exception exception) when (exception is StoreException or SchemaValidationException or StorageException)
        {
            throw new DeclarativeBootstrapException("bootstrap_store_profile_publication_unavailable", exception);
        }

        var id = NativeGraph.Id(proof.Address);
        var action = new BootstrapDeclarativePlanAction(id, BootstrapDeclarativeActionKind.Create, proof.Address.Address,
            proof.Address.ScopeRef, null, null, ResourceGovernance.User, [], ["selected"])
        {
            StoreProfilePublication = new(request.Definition, new(proof.DefinitionUid, proof.DefinitionGeneration,
                proof.DefinitionETag, null), proof.Version, proof.Digest)
        };
        BootstrapDeclarativePlanIssue[] issues = await store.GetExactAsync<StoreProfileVersionResource>(proof.Address, cancellationToken) is null
            ? [] : [new("bootstrap_store_profile_publication_exists", id)];
        var target = new BootstrapDeclarativePlanTarget(BootstrapProfileScope.Instance, ResourceScopeRef.Instance, null);
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, target, null, [], [action], issues, cancellationToken);
        return new([], BootstrapProfileScope.Instance, null, [], plan.Fingerprint, []) { DeclarativePlan = plan };
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteStoreProfilePublicationAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action,
        string key, CancellationToken cancellationToken)
    {
        var approval = action.StoreProfilePublication!;
        var address = ExactAddress(execution, action);
        if (planStoreProfiles is null || planGovernance is null || approval.Draft.Generation is not { } generation || approval.Draft.ETag is not { } etag)
            throw new BootstrapApprovedPreflightException("bootstrap_store_profile_publication_unavailable");
        using var system = scopes.PushSystem();
        if (await store.GetExactAsync<StoreProfileVersionResource>(address, cancellationToken) is not null)
            throw new BootstrapApprovedPreflightException("bootstrap_store_profile_publication_exists");
        var applicationRecord = new ResourceBootstrapApplication("store-profile-publication", "Store profile publication",
            approval.Version, execution.ApplicationId, address.ScopeRef, approval.Definition.Name);
        using var authority = planGovernance.PushBootstrap(applicationRecord,
            (kind, ns, name, _) => kind == address.Kind && ns == address.Namespace && name == address.Name, (_, _, _, _, _) => { });
        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
        try
        {
            _ = await planStoreProfiles.PublishApprovedAsync(approval.Definition,
                new(address, approval.Draft.Uid, generation, etag, approval.Version, approval.Digest), cancellationToken);
        }
        catch (Exception exception) when (exception is StoreException or SchemaValidationException or StorageException)
        {
            throw new BootstrapApprovedPreflightException("bootstrap_store_profile_publication_unavailable", exception);
        }
        return await ObserveStoreProfilePublicationAsync(execution.ApplicationId, action, key, cancellationToken)
            ?? throw new InvalidOperationException("The approved Store profile publication returned no native receipt.");
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ObserveStoreProfilePublicationAsync(Guid applicationId,
        BootstrapDeclarativePlanAction action, string key, CancellationToken cancellationToken)
    {
        if (action.StoreProfilePublication is not { } approval || action.Resource is not { } resource || action.Owner is not { } owner)
            return null;
        var address = new ScopedResourceAddress(owner, resource.Namespace, resource.Kind, resource.Name);
        var stored = await store.GetExactAsync<StoreProfileVersionResource>(address, cancellationToken);
        if (stored is null || stored.Value.Definition != approval.Definition || stored.Value.DefinitionUid != approval.Draft.Uid
            || stored.Value.Version != approval.Version || stored.Value.Digest != approval.Digest
            || stored.Value.Governance.AppliedBy?.ApplicationId != applicationId)
            return null;
        return new(key, address, new(stored.Value.Uid, stored.Value.Generation, stored.ETag, stored.Value.Version));
    }
}
