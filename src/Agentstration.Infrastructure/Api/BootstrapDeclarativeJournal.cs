using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal static class BootstrapDeclarativeJournal
{
    private static readonly TimeSpan MaximumLease = TimeSpan.FromMinutes(2);
    public const int MaximumAttempts = 20;
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public static BootstrapDeclarativeExecution Approve(Guid applicationId, BootstrapDeclarativePlan plan, string expectedFingerprint, Guid actor)
    {
        BootstrapDeclarativePlanBuilder.RequireApplicable(plan, expectedFingerprint, actor);
        if (applicationId == Guid.Empty) throw Invalid("bootstrap_execution_application_required");
        var steps = plan.Actions.Select(action => new BootstrapDeclarativeStep(action.Id,
            ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(new
            {
                ApplicationId = applicationId,
                plan.Fingerprint,
                ActionId = action.Id
            }, Json)), BootstrapDeclarativeStepState.Pending, 0)).ToArray();
        return new(applicationId, plan, steps);
    }

    public static BootstrapDeclarativeExecution Claim(BootstrapDeclarativeExecution record, string worker, DateTimeOffset now, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(worker) || worker.Length > 128 || duration <= TimeSpan.Zero || duration > MaximumLease)
            throw Invalid("bootstrap_execution_lease_invalid");
        if (record.Lease is { } held && held.ExpiresAt > now)
        {
            if (held.Worker != worker) throw Invalid("bootstrap_execution_lease_held");
            return record with { Lease = held with { ExpiresAt = now + duration } };
        }
        var fence = checked(record.Fence + 1);
        var steps = record.Steps.Select(step => step.State == BootstrapDeclarativeStepState.Running
            ? step with { State = BootstrapDeclarativeStepState.Uncertain, Code = "bootstrap_execution_reconciliation_required" }
            : step).ToArray();
        return record with { Fence = fence, Lease = new(worker, fence, now + duration), Steps = steps };
    }

    public static BootstrapDeclarativeExecution Renew(BootstrapDeclarativeExecution record, BootstrapDeclarativeExecutionLease claim,
        DateTimeOffset now, TimeSpan duration)
    {
        EnsureLease(record, claim, now);
        return Claim(record, claim.Worker, now, duration);
    }

    public static BootstrapDeclarativeExecution Begin(BootstrapDeclarativeExecution record, BootstrapDeclarativeExecutionLease claim,
        string actionId, DateTimeOffset now, Guid? reservedWorkspaceUid = null)
    {
        EnsureLease(record, claim, now);
        if (record.CancellationRequested || record.Steps.Any(step => step.State is BootstrapDeclarativeStepState.Running
                or BootstrapDeclarativeStepState.Uncertain or BootstrapDeclarativeStepState.AwaitingApproval
                or BootstrapDeclarativeStepState.Failed or BootstrapDeclarativeStepState.Blocked))
            throw Invalid("bootstrap_execution_not_ready");
        var action = Action(record, actionId);
        if (action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace)
        {
            if (reservedWorkspaceUid is null || reservedWorkspaceUid == Guid.Empty
                || record.ReservedWorkspaceUid is { } reserved && reserved != reservedWorkspaceUid)
                throw Invalid("bootstrap_execution_workspace_identity_required");
            record = record with { ReservedWorkspaceUid = reservedWorkspaceUid };
        }
        else if (reservedWorkspaceUid is not null)
            throw Invalid("bootstrap_execution_workspace_identity_unexpected");
        var current = Step(record, actionId);
        var next = record.Steps.FirstOrDefault(step => !Completed(step.State));
        if (current != next || current.Attempts >= MaximumAttempts || current.State is not (BootstrapDeclarativeStepState.Pending or BootstrapDeclarativeStepState.AwaitingProvider)
            || action.DependsOn.Any(dependency => !Completed(Step(record, dependency).State)))
            throw Invalid("bootstrap_execution_action_not_ready");
        return SetStep(record, current with
        {
            State = BootstrapDeclarativeStepState.Running,
            Attempts = checked(current.Attempts + 1),
            StartedAt = now,
            CompletedAt = null,
            Code = null
        });
    }

    public static BootstrapDeclarativeExecution Commit(BootstrapDeclarativeExecution record, BootstrapDeclarativeExecutionLease claim,
        string actionId, BootstrapDeclarativeEffectReceipt receipt, DateTimeOffset now)
    {
        EnsureLease(record, claim, now);
        var action = Action(record, actionId);
        var step = Step(record, actionId);
        if (Completed(step.State) && step.Receipt == receipt) return record;
        if (step.State is not (BootstrapDeclarativeStepState.Running or BootstrapDeclarativeStepState.Uncertain) || step.Key != receipt.ActionKey)
            throw Invalid("bootstrap_execution_receipt_unexpected");
        ValidateReceipt(record, action, receipt);
        if (receipt.CreatedWorkspace is { } workspace)
            record = record with { CreatedWorkspace = workspace };
        var result = action.Kind == BootstrapDeclarativeActionKind.Retain
            ? BootstrapDeclarativeStepState.Retained : BootstrapDeclarativeStepState.Committed;
        return SetStep(record, step with { State = result, CompletedAt = now, Code = null, Receipt = receipt });
    }

    public static BootstrapDeclarativeExecution Interrupt(BootstrapDeclarativeExecution record, BootstrapDeclarativeExecutionLease claim,
        string actionId, BootstrapDeclarativeStepState outcome, string code, DateTimeOffset now)
    {
        EnsureLease(record, claim, now);
        var step = Step(record, actionId);
        if (step.State != BootstrapDeclarativeStepState.Running
            && !(step.State == BootstrapDeclarativeStepState.Uncertain && outcome == BootstrapDeclarativeStepState.Failed)
            || outcome is not (BootstrapDeclarativeStepState.Uncertain
                or BootstrapDeclarativeStepState.Failed or BootstrapDeclarativeStepState.Blocked
                or BootstrapDeclarativeStepState.AwaitingApproval or BootstrapDeclarativeStepState.AwaitingProvider)
            || !IsIdentifier(code, 128))
            throw Invalid("bootstrap_execution_transition_invalid");
        return SetStep(record, step with { State = outcome, CompletedAt = now, Code = code });
    }

    public static BootstrapDeclarativeExecution Cancel(BootstrapDeclarativeExecution record, DateTimeOffset now) => record with
    {
        CancellationRequested = true,
        Steps = record.Steps.Select(step => step.State is BootstrapDeclarativeStepState.Pending or BootstrapDeclarativeStepState.AwaitingProvider
            or BootstrapDeclarativeStepState.AwaitingApproval or BootstrapDeclarativeStepState.Blocked
            ? step with { State = BootstrapDeclarativeStepState.Cancelled, CompletedAt = now } : step).ToArray()
    };

    internal static void ValidateReceipt(BootstrapDeclarativeExecution record, BootstrapDeclarativePlanAction action,
        BootstrapDeclarativeEffectReceipt receipt)
    {
        if (action.PackVariant is { Kind: BootstrapPackVariantEffectKind.RebindProjection, StoreProducer: { } producer })
        {
            if (receipt.VariantStoreProducer is not { } native || native.Address != producer.Current.Address
                || !ValidNativeRevision(native.Revision) || native.Revision.ETag == producer.Current.Revision.ETag
                || native.Revision with { ETag = producer.Current.Revision.ETag } != producer.Current.Revision)
                throw Invalid("bootstrap_execution_store_producer_receipt_mismatch");
        }
        else if (receipt.VariantStoreProducer is not null)
            throw Invalid("bootstrap_execution_store_producer_receipt_mismatch");
        var requiresStoreState = BootstrapStoreProducerBinding.IsStoreRoot(record.ApprovedPlan.Actions, action);
        if (requiresStoreState ? !BootstrapStoreProducerBinding.IsStateDigest(receipt.NativeStateDigest) : receipt.NativeStateDigest is not null)
            throw Invalid("bootstrap_execution_store_state_mismatch");
        if (action.Kind == BootstrapDeclarativeActionKind.Delete)
        {
            if (action.Delete is not { } deletion || receipt.Address != deletion.Target.Address || receipt.Revision is not { } deleted
                || deleted != action.ExpectedRevision || deleted.Uid != deletion.Target.Uid || deleted.Version is not null || !ValidNativeRevision(deleted)
                || receipt.CreatedWorkspace is not null || receipt.WorkspaceName is not null || receipt.Derived is not null
                || receipt.AepEnrollment is not null || receipt.Unlist is not null || receipt.ProviderReceipt is not null)
                throw Invalid("bootstrap_execution_delete_receipt_mismatch");
            return;
        }
        if (action.Kind == BootstrapDeclarativeActionKind.Unlist)
        {
            if (action.Unlist is not { } approval || receipt.Unlist is not { } unlist || receipt.Address != approval.Target.Address
                || receipt.Revision is not { } native || native != action.ExpectedRevision || native.Uid != approval.Target.Uid || native.Version != approval.Target.Version
                || !ValidNativeRevision(native) || string.IsNullOrWhiteSpace(unlist.LifecycleETag)
                || unlist.LifecycleETag == approval.ExpectedLifecycleETag || receipt.CreatedWorkspace is not null || receipt.WorkspaceName is not null
                || receipt.Derived is not null || receipt.AepEnrollment is not null || receipt.ProviderReceipt is not null)
                throw Invalid("bootstrap_execution_unlist_receipt_mismatch");
            return;
        }
        if (receipt.Unlist is not null) throw Invalid("bootstrap_execution_unlist_receipt_mismatch");
        if (action.AepToolMaterialization is not null
            && (receipt.Revision is not { Version: null } materialized || receipt.ProviderReceipt is not null
                || action.Kind == BootstrapDeclarativeActionKind.Create && materialized.Generation != 1))
            throw Invalid("bootstrap_execution_resource_receipt_mismatch");
        if (action.StoreToolActivation is not null
            && (action.ExpectedRevision is not { Generation: { } generation } approved || receipt.Revision is not { } activated
                || activated.Uid != approved.Uid || activated.Generation != generation + 1 || activated.ETag == approved.ETag || activated.Version is not null))
            throw Invalid("bootstrap_execution_resource_receipt_mismatch");
        if (action.SchemaMigration is not null
            && (action.ExpectedRevision is not { Generation: >= 1 and < long.MaxValue } previous || receipt.Revision is not { } migrated
                || migrated.Uid != previous.Uid || migrated.Generation != previous.Generation + 1 || migrated.ETag == previous.ETag
                || migrated.Version is not null || receipt.ProviderReceipt is not null || receipt.AepEnrollment is not null))
            throw Invalid("bootstrap_execution_resource_receipt_mismatch");
        if (action.StoreProfilePublication is { } publication && receipt.Revision?.Version != publication.Version)
            throw Invalid("bootstrap_execution_resource_receipt_mismatch");
        if (action.SchemaPublication is { } schemaPublication
            && (receipt.Revision is not { Generation: 1 } schemaRevision || schemaRevision.Version != schemaPublication.Version
                || receipt.ProviderReceipt is not null))
            throw Invalid("bootstrap_execution_resource_receipt_mismatch");
        if (action.ProvisionalCatalogues is { Count: > 0 } catalogues)
        {
            if (action.Kind != BootstrapDeclarativeActionKind.Enroll || receipt.AepEnrollment is not { } enrollment
                || receipt.Address is not null || receipt.Revision is not null || receipt.CreatedWorkspace is not null
                || receipt.WorkspaceName is not null || receipt.Derived is not null || receipt.ProviderReceipt is not null
                || !BootstrapProvisionalAepPlan.MatchesInstallation(catalogues[0].Installation, enrollment.Installation))
                throw Invalid("bootstrap_execution_aep_receipt_mismatch");
            var confirmed = new Dictionary<Guid, BootstrapAepInstallationPin>(BootstrapProvisionalAepPlan.ConfirmedInstallations(record))
            { [catalogues[0].Installation.StageId] = enrollment.Installation };
            if (enrollment.Plan is { } mapped && !BootstrapProvisionalAepPlan.Equivalent(record.ApprovedPlan, mapped, confirmed))
                throw Invalid("bootstrap_execution_aep_receipt_mismatch");
            return;
        }
        if (receipt.AepEnrollment is not null) throw Invalid("bootstrap_execution_aep_receipt_mismatch");
        if (action.Kind == BootstrapDeclarativeActionKind.CreateWorkspace)
        {
            var target = record.ApprovedPlan.Target.PlannedWorkspace;
            if (target is null || receipt.CreatedWorkspace is not { TenantId: { } tenant, WorkspaceId: { } workspace }
                || tenant != target.TenantId || workspace == Guid.Empty || workspace != record.ReservedWorkspaceUid || record.CreatedWorkspace is not null
                || !string.Equals(receipt.WorkspaceName, target.Name, StringComparison.Ordinal)
                || receipt.Address is not null || receipt.Revision is not null || receipt.Derived is not null)
                throw Invalid("bootstrap_execution_workspace_receipt_mismatch");
            return;
        }
        if (receipt.CreatedWorkspace is not null || receipt.WorkspaceName is not null)
            throw Invalid("bootstrap_execution_workspace_receipt_mismatch");
        if (action.Resource is { } resource)
        {
            var owner = action.Owner ?? (record.CreatedWorkspace?.WorkspaceId is { } workspace ? ResourceScopeRef.Workspace(workspace) : null);
            if (owner is null || receipt.Address is not { } address
                || address != (action.RetainedPackVariantModel ?? new(owner.Value, resource.Namespace, resource.Kind, resource.Name)))
                throw Invalid("bootstrap_execution_resource_receipt_mismatch");
            if (RequiresDerivedReceipt(action))
            {
                if (receipt.Revision is not null || receipt.Derived is not { } derived || derived.Kind != resource.Kind
                    || derived.NativeKey != (resource.Kind == "ConnectedServiceOperationDiscovery" ? "bootstrap-approved-" + receipt.ActionKey : receipt.ActionKey)
                    || !IsIdentifier(derived.NativeKey, 200) || derived.Outputs.Count is < 1 or > 33
                    || derived.Outputs.Select(output => output.Address).Distinct().Count() != derived.Outputs.Count
                    || derived.Outputs.Any(output => !ValidNativeRevision(output.Revision))
                    || !BootstrapPackApplication.MatchesApprovedDerivedOutputs(record, action, derived)
                    || !(BootstrapStoreProducerBinding.IsBinding(action)
                        ? MatchesStoreProducerBinding(record, action, address, derived)
                        : MatchesDerivedFamily(action.Kind, address.ScopeRef, derived)))
                    throw Invalid("bootstrap_execution_resource_receipt_mismatch");
                return;
            }
            if (receipt.Derived is not null || receipt.Revision is not { } revision || !ValidNativeRevision(revision)
                || action.Kind == BootstrapDeclarativeActionKind.Retain && action.ExpectedRevision != revision
                || action.Kind == BootstrapDeclarativeActionKind.Update && revision.Uid != action.ExpectedRevision?.Uid)
                throw Invalid("bootstrap_execution_resource_receipt_mismatch");
        }
        else if (receipt.Address is not null || receipt.Revision is not null || receipt.Derived is not null || !IsIdentifier(receipt.ProviderReceipt, 256))
            throw Invalid("bootstrap_execution_provider_receipt_required");
    }

    private static bool ValidNativeRevision(BootstrapCompositionDependencyRevision revision) =>
        revision.Uid != Guid.Empty && !string.IsNullOrWhiteSpace(revision.ETag)
        && (revision.Generation is >= 1 || !string.IsNullOrWhiteSpace(revision.Version));

    internal static bool RequiresDerivedReceipt(BootstrapDeclarativePlanAction action) =>
        (action.Manifest is not null || action.UnboundPublication is not null) && action.Resource is { } resource
        && action.Kind is BootstrapDeclarativeActionKind.Create or BootstrapDeclarativeActionKind.Retain
        && RequiresFamilyReceipt(resource.Kind);

    internal static bool RequiresFamilyReceipt(string kind) =>
        kind is "ConnectedServiceOperationDiscovery" or "DataSourceQueryExposure" or "StoreProducerBinding";

    private static bool MatchesStoreProducerBinding(BootstrapDeclarativeExecution record, BootstrapDeclarativePlanAction binding,
        ScopedResourceAddress declaration, BootstrapDerivedEffectReceipt receipt)
    {
        var root = BootstrapStoreProducerBinding.StoreAction(record.ApprovedPlan.Actions, binding);
        var step = root is null ? null : record.Steps.SingleOrDefault(item => item.Id == root.Id);
        return root?.Resource is { } resource && (root.Owner ?? declaration.ScopeRef) == declaration.ScopeRef
            && step is
            {
                State: BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained,
                Receipt: { Address: { } address, Revision: { } prior, NativeStateDigest: { } digest }
            }
            && BootstrapStoreProducerBinding.IsStateDigest(digest) && address.ScopeRef == declaration.ScopeRef && address.Address == resource
            && receipt.Outputs is [var output] && output.Address == address && receipt.RunId is null && output.Revision.Uid == prior.Uid
            && output.Revision.Generation == prior.Generation && output.Revision.Version == prior.Version
            && (binding.Kind == BootstrapDeclarativeActionKind.Retain ? output.Revision == prior : output.Revision.ETag != prior.ETag)
            && receipt.OperationUid == StoreProducerBootstrapResourceHandler.BindingId(declaration, prior.Uid);
    }

    private static bool MatchesDerivedFamily(BootstrapDeclarativeActionKind action, ResourceScopeRef owner, BootstrapDerivedEffectReceipt receipt)
    {
        if (receipt.Kind == "ConnectedServiceOperationDiscovery")
        {
            var attempts = receipt.Outputs.Where(output => output.Address.Kind == receipt.Kind).ToArray();
            return receipt.Outputs.Any(output => output.Address.Kind == "ConnectedServiceOperation")
                && receipt.Outputs.All(output => output.Address.Kind is "ConnectedServiceOperation" or "ConnectedServiceOperationDiscovery")
                && (action == BootstrapDeclarativeActionKind.Retain
                    ? attempts.Length == 0 && receipt.OperationUid is null && receipt.RunId is null
                    : attempts.Length == 1 && attempts[0].Address.ScopeRef == owner
                        && attempts[0].Revision.Uid == receipt.OperationUid && IsIdentifier(receipt.RunId, 256));
        }
        return receipt.Kind == "DataSourceQueryExposure" && receipt.RunId is null
            && receipt.Outputs.All(output => output.Address.ScopeRef == owner)
            && receipt.Outputs.Select(output => output.Address.Kind).Order(StringComparer.Ordinal)
                .SequenceEqual(["DataSourceQuery", "DataSourceQueryVersion", "Tool", "ToolSetVersion"])
            && receipt.Outputs.Single(output => output.Address.Kind == "DataSourceQuery").Revision.Uid == receipt.OperationUid;
    }

    private static void EnsureLease(BootstrapDeclarativeExecution record, BootstrapDeclarativeExecutionLease claim, DateTimeOffset now)
    {
        if (record.Lease is not { } lease || claim.Fence != record.Fence || lease.Fence != claim.Fence || lease.Worker != claim.Worker
            || lease.ExpiresAt <= now)
            throw Invalid("bootstrap_execution_stale_fence");
    }

    private static BootstrapDeclarativePlanAction Action(BootstrapDeclarativeExecution record, string id) =>
        record.ApprovedPlan.Actions.SingleOrDefault(action => action.Id == id) ?? throw Invalid("bootstrap_execution_action_unknown");

    private static BootstrapDeclarativeStep Step(BootstrapDeclarativeExecution record, string id) =>
        record.Steps.SingleOrDefault(step => step.Id == id) ?? throw Invalid("bootstrap_execution_action_unknown");

    private static BootstrapDeclarativeExecution SetStep(BootstrapDeclarativeExecution record, BootstrapDeclarativeStep change) =>
        record with { Steps = record.Steps.Select(step => step.Id == change.Id ? change : step).ToArray() };

    private static bool Completed(BootstrapDeclarativeStepState state) =>
        state is BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained;

    private static bool IsIdentifier(string? value, int maximumLength) => value is { Length: > 0 } && value.Length <= maximumLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or ':');

    private static DeclarativeBootstrapException Invalid(string code) => new(code);
}
