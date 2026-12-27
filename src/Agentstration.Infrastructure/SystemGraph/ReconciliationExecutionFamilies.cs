using System.Globalization;
using System.Text.Json;
using Agentstration.Agents;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Identity.Contracts;
using Agentstration.Reconciliation;
using Agentstration.Reconciliation.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.SystemGraph;

internal sealed class ReconciliationExecutionFamilies(AgentManagementService agents, FlowService flows, ToolSetService toolSets,
    ToolDefinitionService tools, IResourceScopeOperations scopes,
    ICurrentRequestContext requests, ISystemGraphAuthorization graphAuthorization, IAuthorizationService permissions,
    IPlatformAuthorizationService platformAuthorization) : IReconciliationExecutionFamilies
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ReconciliationExecutionKey> GetOperationKeyAsync(Guid operationId, CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty) throw new ReconciliationPreviewException("reconciliation_request_invalid");
        _ = await graphAuthorization.GetContextAsync(cancellationToken);
        if (requests.ActorPrincipalId is not { } actor) throw new ReconciliationPreviewException("reconciliation_execution_forbidden");
        return new(actor, scopes.DefaultScopeRef(AgentResourceKinds.Agent).Value, operationId);
    }

    public async Task<bool> HasCurrentWritePermissionAsync(ReconciliationExecutionKey key, CancellationToken ct)
    {
        var mode = requests.AccessMode;
        if (mode is not (ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.Workspace or ControlPlaneAccessMode.Tenant
                or ControlPlaneAccessMode.TenantAdministration)
            || requests.ActorPrincipalId != key.ActorId
            || scopes.DefaultScopeRef(AgentResourceKinds.Agent).Value != key.Scope)
            return false;

        if (mode == ControlPlaneAccessMode.Instance)
            return await platformAuthorization.IsPlatformAdministratorAsync(key.ActorId, ct);

        var current = requests.Current;
        if (current.PrincipalId != key.ActorId) return false;
        // Like CanWriteResources, Tenant Administration uses Tenant grants, independent of the operational Workspace.
        if (mode == ControlPlaneAccessMode.TenantAdministration) current = current with { WorkspaceId = Guid.Empty };
        return await permissions.HasPermissionAsync(current, AuthorizationPermissions.ResourcesWrite, ct);
    }

    public async Task<ReviewedReconciliationCohort?> ReviewAsync(ReconciliationFirstCohort selection, CancellationToken ct)
    {
        var owner = selection.Agent.Identity.OwnerScope;
        if (owner != scopes.DefaultScopeRef(AgentResourceKinds.Agent) || selection.Flow.Identity.OwnerScope != owner
            || selection.FlowVersion.Evidence?.Publication is not { } sourceVersion)
            return null;
        try
        {
            var agent = await agents.ReviewModelProfileAdoptionAsync(owner, selection.Agent.Identity.Namespace, selection.Agent.Identity.Name, ct);
            if (agent.Status != AgentModelProfileAdoptionStatus.Eligible || agent.Evidence is not { } evidence
                || !Matches(selection.Agent, evidence.Agent) || !Matches(selection.AgentRevision, evidence.SourceRevision)
                || selection.AgentRevision.Evidence?.Hash != evidence.SourceDefinitionHash
                || selection.PreviousProfile.Identity.ResourceUid != evidence.PinnedProfile.Uid
                || selection.PreviousProfile.Evidence?.Generation != evidence.PinnedProfile.Generation
                || !Matches(selection.CurrentProfile, evidence.ProposedProfile)
                || selection.CurrentProfile.Evidence?.Generation != evidence.ProposedProfile.Generation)
                return null;
            var version = await InFlowOwnerAsync(owner, token => flows.ReviewAgentAdoptionAsync(owner,
                new FlowId(selection.Flow.Identity.Name, selection.Flow.Identity.Namespace), sourceVersion,
                selection.TargetFlowVersion, PreviousAgent(evidence), token), ct);
            if (version.FlowUid != selection.Flow.Identity.ResourceUid || version.DefinitionETag != selection.Flow.Evidence?.ETag
                || version.SourceETag != selection.FlowVersion.Evidence?.ETag || version.SourceHash != selection.FlowVersion.Evidence?.Hash)
                return null;
            return new(owner, selection, JsonSerializer.Serialize(evidence, Json), JsonSerializer.Serialize(version, Json));
        }
        catch (Exception exception) when (IsReviewRefusal(exception))
        {
            return null;
        }
    }

    public async Task<bool> IsVisibleAsync(ReviewedReconciliationCohort cohort, CancellationToken ct)
    {
        if (scopes.DefaultScopeRef(AgentResourceKinds.Agent) != cohort.Owner) return false;
        var context = await graphAuthorization.GetContextAsync(ct);
        foreach (var node in new[] { cohort.Selection.CurrentProfile, cohort.Selection.Agent, cohort.Selection.AgentRevision, cohort.Selection.Flow })
        {
            var access = await graphAuthorization.EvaluateAsync(node.Identity, context, ct);
            if (!access.Discover || !access.InspectBindings) return false;
        }
        return true;
    }

    public async Task<ReconciliationFamilyOutcome> AdoptAsync(ReviewedReconciliationCohort cohort, Guid actionId, CancellationToken ct)
    {
        var agent = Deserialize<AgentModelProfileAdoptionEvidence>(cohort.AgentEvidence);
        var flow = Deserialize<FlowAgentAdoptionEvidence>(cohort.FlowEvidence);
        try
        {
            var recovered = await agents.FindModelProfileAdoptionResultAsync(actionId, agent, ct);
            if (recovered is not null) return AgentOutcome(recovered);

            var reviewedFlow = await InFlowOwnerAsync(cohort.Owner, token => flows.ReviewAgentAdoptionAsync(cohort.Owner,
                flow.Flow, flow.SourceVersion, flow.TargetVersion, flow.ExpectedAgent, token), ct);
            if (reviewedFlow != flow) return new("blocked", "review-stale");
            return AgentOutcome(await agents.AdoptModelProfileAsync(actionId, agent, ct));
        }
        catch (Exception exception) when (IsReviewRefusal(exception))
        {
            // An identical attempt can commit before this one detects stale Flow evidence.
            // Recover its committed Agent result even when the Flow is now unavailable.
            try
            {
                var recovered = await agents.FindModelProfileAdoptionResultAsync(actionId, agent, ct);
                if (recovered is not null) return AgentOutcome(recovered);
            }
            catch (Exception denied) when (IsReviewRefusal(denied)) { }
            return new("blocked", "agent-adoption-refused");
        }
        catch (System.Data.Common.DbException)
        {
            return new("retry-required", "action-result-unavailable");
        }
    }

    public async Task<ReconciliationFamilyOutcome> PublishAsync(ReviewedReconciliationCohort cohort, Guid actionId,
        string adoptionReceipt, CancellationToken ct)
    {
        var adopted = Deserialize<AgentModelProfileAdoptionPublication>(adoptionReceipt);
        var flow = Deserialize<FlowAgentAdoptionEvidence>(cohort.FlowEvidence);
        var target = new FlowTargetReference(FlowTargetKind.Agent, adopted.Agent.Name,
            adopted.Agent.Generation.ToString(CultureInfo.InvariantCulture), adopted.Agent.Namespace, adopted.Agent.Scope,
            adopted.Agent.Uid, adopted.Revision.Uid, adopted.DefinitionHash);
        try
        {
            var publication = await InFlowOwnerAsync(cohort.Owner, token => flows.PublishAgentAdoptionAsync(actionId, flow, target, token), ct);
            return new("published", Publication: publication.Version);
        }
        catch (Exception exception) when (IsReviewRefusal(exception))
        {
            return new("blocked", "flow-publication-refused");
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            return new("retry-required", "action-result-unavailable");
        }
    }

    public async Task<ReviewedToolSetReconciliation?> ReviewToolSetAsync(ReconciliationToolSetSelection selection, CancellationToken ct)
    {
        var owner = selection.ToolSet.Identity.OwnerScope;
        var ns = selection.ToolSet.Identity.Namespace;
        if (owner != scopes.DefaultScopeRef(ToolResourceKinds.ToolSet) || selection.ToolSetVersion.Identity != selection.ToolSet.Identity
            || selection.FromRelay.Identity.OwnerScope != owner || selection.ToRelay.Identity.OwnerScope != owner
            || selection.FromRelay.Identity.Namespace != ns || selection.ToRelay.Identity.Namespace != ns
            || selection.ToolSetVersion.Evidence is not { Publication: { } sourceVersion, PublicationUid: { } sourceUid })
            return null;

        try
        {
            var evidence = await toolSets.ReviewRelayAdoptionAsync(owner, ns, selection.ToolSet.Identity.Name,
                sourceVersion, selection.TargetVersion, selection.FromRelay.Identity.Name, selection.ToRelay.Identity.Name, ct);
            if (!Matches(selection.ToolSet, evidence.Draft) || evidence.Source.Uid != sourceUid
                || !Matches(selection.FromRelay, evidence.FromRelay) || !Matches(selection.ToRelay, evidence.ToRelay))
                return null;
            return new(owner, selection, JsonSerializer.Serialize(evidence, Json));
        }
        catch (Exception exception) when (IsReviewRefusal(exception))
        {
            return null;
        }
    }

    public async Task<bool> IsToolSetVisibleAsync(ReviewedToolSetReconciliation review, CancellationToken ct)
    {
        if (scopes.DefaultScopeRef(ToolResourceKinds.ToolSet) != review.Owner) return false;
        var context = await graphAuthorization.GetContextAsync(ct);
        foreach (var node in new[] { review.Selection.ToolSet, review.Selection.ToolSetVersion, review.Selection.FromRelay, review.Selection.ToRelay })
        {
            var access = await graphAuthorization.EvaluateAsync(node.Identity, context, ct);
            if (!access.Discover || !access.InspectBindings) return false;
        }
        return true;
    }

    public async Task<ReconciliationFamilyOutcome> PublishToolSetAsync(ReviewedToolSetReconciliation review, Guid actionId, CancellationToken ct)
    {
        var evidence = Deserialize<ToolSetRelayAdoptionEvidence>(review.Evidence);
        try
        {
            await toolSets.AdoptRelayAsync(actionId, evidence, ct);
            return new("published", Publication: evidence.TargetVersion);
        }
        catch (Exception exception) when (IsReviewRefusal(exception))
        {
            return new("blocked", "tool-set-publication-refused");
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            return new("retry-required", "action-result-unavailable");
        }
    }

    public async Task<ReviewedToolRelayPublication?> ReviewToolRelayAsync(ReconciliationToolRelaySelection selection, CancellationToken ct)
    {
        var draft = selection.RelayDraft;
        var upstream = selection.CurrentUpstream;
        var owner = draft.Identity.OwnerScope;
        var ns = draft.Identity.Namespace;
        if (owner != scopes.DefaultScopeRef(ToolResourceKinds.ToolDefinition) || selection.PreviousPublication.Identity != draft.Identity
            || selection.PreviousUpstream.Identity != upstream.Identity || upstream.Identity.OwnerScope != owner || upstream.Identity.Namespace != ns
            || selection.PreviousUpstream.Evidence?.Generation is not { } previousGeneration
            || upstream.Evidence?.Generation is not { } currentGeneration
            || selection.PreviousPublication.Evidence is not { Publication: { } sourceVersion, PublicationUid: { } sourceUid })
            return null;

        try
        {
            var evidence = await tools.ReviewRelayPublicationAsync(owner, ns, draft.Identity.Name, sourceVersion,
                selection.TargetVersion, previousGeneration, upstream.Identity.ResourceUid, currentGeneration, ct);
            if (!Matches(draft, evidence.Draft) || !Matches(upstream, evidence.Upstream) || evidence.PreviousPublication.Uid != sourceUid)
                return null;
            return new(owner, selection, JsonSerializer.Serialize(evidence, Json));
        }
        catch (Exception exception) when (exception is ToolDefinitionValidationException || IsReviewRefusal(exception))
        {
            return null;
        }
    }

    public async Task<bool> IsToolRelayVisibleAsync(ReviewedToolRelayPublication review, CancellationToken ct)
    {
        if (scopes.DefaultScopeRef(ToolResourceKinds.ToolDefinition) != review.Owner) return false;
        var context = await graphAuthorization.GetContextAsync(ct);
        foreach (var node in new[] { review.Selection.RelayDraft, review.Selection.CurrentUpstream })
        {
            var access = await graphAuthorization.EvaluateAsync(node.Identity, context, ct);
            if (!access.Discover || !access.InspectBindings) return false;
        }
        return true;
    }

    public async Task<ReconciliationFamilyOutcome> PublishToolRelayAsync(ReviewedToolRelayPublication review, Guid actionId, CancellationToken ct)
    {
        var evidence = Deserialize<ToolRelayPublicationEvidence>(review.Evidence);
        try
        {
            await tools.PublishReviewedRelayAsync(actionId, evidence, ct);
            return new("published", Publication: evidence.TargetVersion);
        }
        catch (Exception exception) when (exception is ToolDefinitionValidationException || IsReviewRefusal(exception))
        {
            return new("blocked", "tool-relay-publication-refused");
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            return new("retry-required", "action-result-unavailable");
        }
    }

    public async Task<ReviewedAgentToolSetAdoption?> ReviewAgentToolSetAsync(ReconciliationAgentToolSetSelection selection, CancellationToken ct)
    {
        var agent = selection.PreparedAgent;
        var revision = selection.SourceRevision;
        var toolSet = selection.TargetToolSet.Identity;
        var owner = agent.Identity.OwnerScope;
        var ns = agent.Identity.Namespace;
        if (owner != scopes.DefaultScopeRef(AgentResourceKinds.Agent) || revision.Identity.OwnerScope != owner
            || revision.Identity.Namespace != ns || toolSet.OwnerScope != owner || toolSet.Namespace != ns
            || selection.PreviousToolSet.Identity != toolSet
            || selection.PreviousToolSet.Evidence is not { Publication: { } previousVersion, PublicationUid: { } previousUid, Hash: { } previousHash }
            || selection.TargetToolSet.Evidence is not { Publication: { } targetVersion, PublicationUid: { } targetUid, Hash: { } targetHash })
            return null;

        try
        {
            var evidence = await agents.ReviewToolSetAdoptionAsync(owner, ns, agent.Identity.Name, revision.Identity.Name,
                toolSet.Name, previousVersion, targetVersion, ct);
            if (!Matches(agent, evidence.Agent) || agent.Evidence?.Generation != evidence.Agent.Generation
                || !Matches(revision, evidence.SourceRevision) || revision.Evidence?.Hash != evidence.SourceDefinitionHash
                || evidence.ToolSet.Uid != toolSet.ResourceUid || evidence.PreviousToolSet.Uid != previousUid
                || evidence.TargetToolSet.Uid != targetUid || evidence.PreviousHash != previousHash || evidence.TargetHash != targetHash)
                return null;
            FlowAgentAdoptionEvidence? flowEvidence = null;
            if (selection.Flow is { } flow)
            {
                if (flow.Definition.Identity.OwnerScope != owner || flow.Publication.Identity != flow.Definition.Identity
                    || flow.Publication.Evidence?.Publication is not { } sourceVersion)
                    return null;
                var expectedAgent = new FlowTargetReference(FlowTargetKind.Agent, evidence.Agent.Name,
                    (evidence.Agent.Generation - 1).ToString(CultureInfo.InvariantCulture), evidence.Agent.Namespace, owner,
                    evidence.Agent.Uid, evidence.SourceRevision.Uid, evidence.SourceDefinitionHash);
                flowEvidence = await InFlowOwnerAsync(owner, token => flows.ReviewAgentAdoptionAsync(owner,
                    new FlowId(flow.Definition.Identity.Name, flow.Definition.Identity.Namespace), sourceVersion,
                    flow.TargetVersion, expectedAgent, token, FlowAgentAdoptionOrigin.ToolSet), ct);
                if (flowEvidence.FlowUid != flow.Definition.Identity.ResourceUid || flowEvidence.DefinitionETag != flow.Definition.Evidence?.ETag
                    || flowEvidence.SourceETag != flow.Publication.Evidence?.ETag || flowEvidence.SourceHash != flow.Publication.Evidence?.Hash)
                    return null;
            }
            return new(owner, selection, JsonSerializer.Serialize(evidence, Json),
                flowEvidence is null ? null : JsonSerializer.Serialize(flowEvidence, Json));
        }
        catch (Exception exception) when (IsAgentToolSetRefusal(exception))
        {
            return null;
        }
    }

    public async Task<bool> IsAgentToolSetVisibleAsync(ReviewedAgentToolSetAdoption review, CancellationToken ct)
    {
        if (scopes.DefaultScopeRef(AgentResourceKinds.Agent) != review.Owner) return false;
        var context = await graphAuthorization.GetContextAsync(ct);
        var selected = review.Selection;
        SystemGraphNode[] visible = selected.Flow is { } flow
            ? [selected.PreparedAgent, selected.SourceRevision, selected.TargetToolSet, flow.Definition]
            : [selected.PreparedAgent, selected.SourceRevision, selected.TargetToolSet];
        foreach (var node in visible)
        {
            var access = await graphAuthorization.EvaluateAsync(node.Identity, context, ct);
            if (!access.Discover || !access.InspectBindings) return false;
        }
        return true;
    }

    public async Task<ReconciliationFamilyOutcome> AdoptAgentToolSetAsync(ReviewedAgentToolSetAdoption review, Guid actionId, CancellationToken ct)
    {
        var evidence = Deserialize<AgentToolSetAdoptionEvidence>(review.Evidence);
        try
        {
            if (review.FlowEvidence is { } reviewedFlow)
            {
                if (await agents.FindToolSetAdoptionResultAsync(actionId, evidence, ct) is { } recovered)
                    return ToolSetAdoptionOutcome(evidence, recovered);
                var flow = Deserialize<FlowAgentAdoptionEvidence>(reviewedFlow);
                if (!await IsFlowReviewCurrentAsync(flow, ct))
                {
                    // A concurrent attempt may have committed the Agent before the Flow changed.
                    recovered = await agents.FindToolSetAdoptionResultAsync(actionId, evidence, ct);
                    return recovered is null ? new("blocked", "review-stale") : ToolSetAdoptionOutcome(evidence, recovered);
                }
            }
            return ToolSetAdoptionOutcome(evidence, await agents.AdoptToolSetAsync(actionId, evidence, ct));
        }
        catch (AgentToolSetAdoptionReceiptAccessException)
        {
            // The immutable revision exists. A caller who can no longer read the receipt cannot turn it into a refusal.
            throw new ReconciliationPreviewException("reconciliation_execution_forbidden");
        }
        catch (Exception exception) when (IsAgentToolSetRefusal(exception))
        {
            return new("blocked", "agent-tool-set-adoption-refused");
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            return new("retry-required", "action-result-unavailable");
        }
    }

    private async Task<bool> IsFlowReviewCurrentAsync(FlowAgentAdoptionEvidence flow, CancellationToken ct)
    {
        try
        {
            var current = await InFlowOwnerAsync(flow.Owner, token => flows.ReviewAgentAdoptionAsync(flow.Owner,
                flow.Flow, flow.SourceVersion, flow.TargetVersion, flow.ExpectedAgent, token, flow.Origin), ct);
            return current == flow;
        }
        catch (Exception exception) when (IsReviewRefusal(exception))
        {
            return false;
        }
    }

    public async Task<ReconciliationFamilyOutcome> PublishAgentToolSetFlowAsync(ReviewedAgentToolSetAdoption review,
        Guid agentActionId, Guid flowActionId, string adoptionReceipt, CancellationToken ct)
    {
        var agent = Deserialize<AgentToolSetAdoptionEvidence>(review.Evidence);
        var flow = Deserialize<FlowAgentAdoptionEvidence>(review.FlowEvidence!);
        var expected = Deserialize<AgentToolSetAdoptionReceipt>(adoptionReceipt);
        try
        {
            var committed = await agents.FindToolSetAdoptionResultAsync(agentActionId, agent, ct);
            if (committed is null || committed != expected || flow.Origin != FlowAgentAdoptionOrigin.ToolSet)
                return new("blocked", "flow-publication-refused");
            var target = new FlowTargetReference(FlowTargetKind.Agent, agent.Agent.Name,
                agent.Agent.Generation.ToString(CultureInfo.InvariantCulture), agent.Agent.Namespace, review.Owner,
                agent.Agent.Uid, committed.Revision.Uid, committed.DefinitionHash);
            var stamps = new FlowAgentAdoptionRevisionStamps(agent.Agent.ETag, committed.Revision.ETag);
            var published = await InFlowOwnerAsync(review.Owner,
                token => flows.PublishAgentAdoptionAsync(flowActionId, flow, target, token, stamps), ct);
            return new("published", Publication: published.Version);
        }
        catch (Exception exception) when (exception is AgentToolSetAdoptionReceiptAccessException || IsAgentToolSetRefusal(exception))
        {
            return new("blocked", "flow-publication-refused");
        }
        catch (Exception exception) when (exception is System.Data.Common.DbException or Microsoft.EntityFrameworkCore.DbUpdateException)
        {
            return new("retry-required", "action-result-unavailable");
        }
    }

    private static ReconciliationFamilyOutcome ToolSetAdoptionOutcome(AgentToolSetAdoptionEvidence evidence, AgentToolSetAdoptionReceipt receipt) =>
        new("published", Publication: evidence.Agent.Generation.ToString(CultureInfo.InvariantCulture),
            ContinuationEvidence: JsonSerializer.Serialize(receipt, Json));

    private static bool IsAgentToolSetRefusal(Exception exception) => exception is AgentDefinitionValidationException
        or ResourceReferenceAmbiguousException or ResourceReferenceOutsideScopeException
        || IsReviewRefusal(exception);

    private static ReconciliationFamilyOutcome AgentOutcome(AgentModelProfileAdoptionResult result) => result.Status switch
    {
        AgentModelProfileAdoptionStatus.Published when result.Publication is { } published =>
            new("published", Publication: published.Agent.Generation.ToString(CultureInfo.InvariantCulture),
                ContinuationEvidence: JsonSerializer.Serialize(published, Json)),
        AgentModelProfileAdoptionStatus.Failed => new("retry-required", "action-result-unavailable"),
        _ => new("blocked", "agent-adoption-refused")
    };

    private static FlowTargetReference PreviousAgent(AgentModelProfileAdoptionEvidence evidence) => new(FlowTargetKind.Agent,
        evidence.Agent.Name, evidence.Agent.Generation.ToString(CultureInfo.InvariantCulture), evidence.Agent.Namespace,
        evidence.Agent.Scope, evidence.Agent.Uid, evidence.SourceRevision.Uid, evidence.SourceDefinitionHash);

    private static bool Matches(SystemGraphNode node, AgentAdoptionResourceVersion version) =>
        node.Identity.ResourceUid == version.Uid && node.Identity.OwnerScope == version.Scope && node.Identity.Namespace == version.Namespace
        && node.Identity.Kind == version.Kind && node.Identity.Name == version.Name
        && (node.Evidence?.ETag is null || node.Evidence.ETag == version.ETag);

    private static bool Matches(SystemGraphNode node, ToolSetRelayAdoptionStamp value) =>
        node.Identity == new SystemGraphIdentity(value.Uid, value.Scope, value.Namespace, value.Kind, value.Name)
        && node.Evidence?.Generation == value.Generation && node.Evidence.ETag == value.ETag;

    private static bool Matches(SystemGraphNode node, ToolRelayPublicationStamp value) =>
        node.Identity == new SystemGraphIdentity(value.Uid, value.Scope, value.Namespace, value.Kind, value.Name)
        && node.Evidence?.Generation == value.Generation && node.Evidence.ETag == value.ETag;

    private Task<T> InFlowOwnerAsync<T>(ResourceScopeRef owner, Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
        scopes.WriteAsync("Flow", owner, AuthorizationPermissions.ResourcesWrite, action, ct);

    private static bool IsReviewRefusal(Exception exception) => exception is FlowValidationException or FlowConcurrencyException or FlowNotFoundException
        or ResourceScopeAccessDeniedException or ResourceScopePolicyException or AuthorizationDeniedException or ResourceNotFoundException
        or ToolSetValidationException or ResourceConcurrencyException;

    private static T Deserialize<T>(string value) where T : class => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new ReconciliationPreviewException("reconciliation_operation_unavailable");
}
