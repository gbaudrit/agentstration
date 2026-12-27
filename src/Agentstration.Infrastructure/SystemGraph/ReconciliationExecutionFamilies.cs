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

namespace Agentstration.Infrastructure.SystemGraph;

internal sealed class ReconciliationExecutionFamilies(AgentManagementService agents, FlowService flows, IResourceScopeOperations scopes,
    ICurrentRequestContext requests, ISystemGraphAuthorization graphAuthorization) : IReconciliationExecutionFamilies
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<ReconciliationExecutionKey> GetOperationKeyAsync(Guid operationId, CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty) throw new ReconciliationPreviewException("reconciliation_request_invalid");
        _ = await graphAuthorization.GetContextAsync(cancellationToken);
        if (requests.ActorPrincipalId is not { } actor) throw new ReconciliationPreviewException("reconciliation_execution_forbidden");
        return new(actor, scopes.DefaultScopeRef(AgentResourceKinds.Agent).Value, operationId);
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
            return new("published", Publication: publication.Value.Version);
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

    private Task<T> InFlowOwnerAsync<T>(ResourceScopeRef owner, Func<CancellationToken, Task<T>> action, CancellationToken ct) =>
        scopes.WriteAsync("Flow", owner, AuthorizationPermissions.ResourcesWrite, action, ct);

    private static bool IsReviewRefusal(Exception exception) => exception is FlowValidationException or FlowConcurrencyException or FlowNotFoundException
        or ResourceScopeAccessDeniedException or ResourceScopePolicyException or AuthorizationDeniedException or ResourceNotFoundException;

    private static T Deserialize<T>(string value) where T : class => JsonSerializer.Deserialize<T>(value, Json)
        ?? throw new ReconciliationPreviewException("reconciliation_operation_unavailable");
}
