using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Stores;
using Agentstration.Tools;

namespace Agentstration.Web.Hosting;

public sealed partial class DeclarativeBootstrapService
{
    internal StoreToolActivationBootstrapHandler? StoreToolActivationHandler =>
        handlers.TryGetValue(StoreToolActivationBootstrapHandler.ResourceKind, out var handler) ? handler as StoreToolActivationBootstrapHandler : null;
}

public sealed partial class BootstrapProfileManagementService
{
    private async Task<BootstrapCompositionPreview> PreviewStoreToolActivationAsync(BootstrapProfileSelection selection,
        BootstrapDeclarativePlanOptions options, Guid actor, CancellationToken cancellationToken)
    {
        BootstrapDeclarativePlanBuilder.ValidateOptions(options);
        if (selection.Target is not null || selection.Composition is not null || selection.Profiles.Count != 0
            || selection.Source is not null || selection.Variant is not null || selection.Applications is { Count: > 0 }
            || selection.Bindings is { Count: > 0 } || selection.Inputs is { Count: > 0 } || selection.ExpectedProfiles is { Count: > 0 })
            throw new DeclarativeBootstrapException("bootstrap_store_tool_activation_selection_invalid");

        var handler = bootstrap.StoreToolActivationHandler ?? throw new DeclarativeBootstrapException("bootstrap_store_tool_activation_unavailable");
        using var system = scopes.PushSystem();
        BootstrapDeclarativePlanAction action;
        try
        {
            action = await handler.InspectAsync(options.ActivateStoreTool!, cancellationToken);
        }
        catch (Exception exception) when (IsStoreToolActivationPreflightFailure(exception))
        {
            throw new DeclarativeBootstrapException("bootstrap_store_tool_activation_unavailable", exception);
        }
        var target = new BootstrapDeclarativePlanTarget(BootstrapProfileScope.Instance, ResourceScopeRef.Instance, null);
        var plan = BootstrapDeclarativePlanBuilder.Build(actor, options, target, null, [], [action], [], cancellationToken);
        return new([], BootstrapProfileScope.Instance, null, [], plan.Fingerprint, []) { DeclarativePlan = plan };
    }

    private async Task<BootstrapDeclarativeEffectReceipt> ExecuteStoreToolActivationAsync(BootstrapApplicationResource application,
        BootstrapDeclarativeExecution execution, BootstrapDeclarativeExecutionLease claim, BootstrapDeclarativePlanAction action,
        string key, CancellationToken cancellationToken)
    {
        using var system = scopes.PushSystem();
        var handler = bootstrap.StoreToolActivationHandler ?? throw new BootstrapApprovedPreflightException("bootstrap_store_tool_activation_unavailable");
        var proof = StoreToolProof(execution.ApplicationId, action, key)
            ?? throw new BootstrapApprovedPreflightException("bootstrap_store_tool_activation_selection_invalid");
        try
        {
            var current = await handler.InspectAsync(action.StoreToolActivation!.Request, cancellationToken);
            if (current.Resource != action.Resource || current.Owner != action.Owner || current.ExpectedRevision != action.ExpectedRevision
                || current.StoreToolActivation != action.StoreToolActivation)
                throw new BootstrapApprovedPreflightException("bootstrap_store_tool_activation_changed");
        }
        catch (Exception exception) when (IsStoreToolActivationPreflightFailure(exception))
        {
            throw new BootstrapApprovedPreflightException("bootstrap_store_tool_activation_changed", exception);
        }

        await RequireDeclarativeFenceAsync(application, claim, cancellationToken);
        await handler.ActivateApprovedAsync(proof, cancellationToken);
        return await ObserveStoreToolActivationAsync(execution.ApplicationId, action, key, cancellationToken)
            ?? throw new InvalidOperationException("The approved Store Tool activation returned no native receipt.");
    }

    private async Task<BootstrapDeclarativeEffectReceipt?> ObserveStoreToolActivationAsync(Guid applicationId,
        BootstrapDeclarativePlanAction action, string key, CancellationToken cancellationToken)
    {
        if (bootstrap.StoreToolActivationHandler is not { } handler || StoreToolProof(applicationId, action, key) is not { } proof)
            return null;
        var receipt = await handler.ObserveApprovedAsync(proof, cancellationToken);
        return receipt is null ? null : new(key, proof.Tool, new(proof.ToolUid, receipt.ToolGeneration, receipt.ToolETag, null));
    }

    private static StoreToolActivationProof? StoreToolProof(Guid applicationId, BootstrapDeclarativePlanAction action, string key)
    {
        if (action is not
            {
                Kind: BootstrapDeclarativeActionKind.Update, Resource: { Kind: ToolResourceKinds.Tool } tool, Owner: { } owner,
                ExpectedRevision: { Generation: { } generation, ETag: { } etag } revision, StoreToolActivation: { } approval
            } || owner != ResourceScopeRef.Instance)
            return null;
        var address = new ScopedResourceAddress(owner, tool.Namespace, tool.Kind, tool.Name);
        var profile = approval.Request;
        return new(applicationId, key, address, revision.Uid, generation, etag, approval.Installation,
            approval.InstallationUid, approval.InstallationGeneration, profile.Profile, profile.ProfileUid, profile.ProfileDigest, approval.MappingDigest);
    }

    private static bool IsStoreToolActivationPreflightFailure(Exception exception) =>
        exception is StoreException or StorageException or ToolResourceValidationException or InvalidOperationException;
}
