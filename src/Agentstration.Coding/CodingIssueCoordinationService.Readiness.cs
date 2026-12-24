using Agentstration.Application.Work;
using Agentstration.Coding.Contracts;
using Agentstration.Flows;
using Agentstration.Resources;
using Agentstration.Work;

namespace Agentstration.Coding;

public sealed partial class CodingIssueCoordinationService
{
    public async Task<Result<CodingIssueReadiness>> ReadinessAsync(WorkspaceId workspaceId, WorkProjectId projectId, WorkPlanId planId, CancellationToken token)
    {
        var project = await projects.GetAsync(workspaceId, projectId, token);
        if (!project.IsSuccess) return Result<CodingIssueReadiness>.Failure(project.ErrorCode!);
        if (!project.Value!.Definition.PlanIds.Contains(planId)) return Result<CodingIssueReadiness>.Failure("work_project_plan_not_associated");
        var local = await plans.GetAsync(workspaceId, planId, token);
        if (!local.IsSuccess) return Result<CodingIssueReadiness>.Failure(local.ErrorCode!);
        if (project.Value.Definition.Sharing is null)
        {
            var retained = await sharing.GetPlanOperationAsync(workspaceId, projectId, planId, token);
            if (!retained.IsSuccess && retained.ErrorCode != "work_project_plan_operation_not_found")
                return Result<CodingIssueReadiness>.Failure(retained.ErrorCode!);
            return Readiness(projectId, planId, null, null, retained.IsSuccess
                ? [Wait(null, planId, "sharing_connection_required")] : []);
        }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try { return await ObserveAsync(project.Value, planId, linked.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Readiness(projectId, planId, null, null, [Wait(null, planId, "authority_timeout")]);
        }
    }
    private async Task<Result<CodingIssueReadiness>> ObserveAsync(WorkProjectSnapshot project, WorkPlanId planId, CancellationToken token)
    {
        var pulled = await sharing.PullAsync(project.WorkspaceId, project.Id, null, token);
        if (!pulled.IsSuccess) return Readiness(project.Id, planId, null, null, [Wait(null, planId, pulled.ErrorCode!)]);
        var shared = SharedPlans(pulled.Value!);
        var target = shared.SingleOrDefault(value => value.Plan.PlanId == planId).Plan;
        if (target is null) return Readiness(project.Id, planId, null, null, [Wait(null, planId, "shared_plan_missing")]);
        if (target.Issue is not { } issue)
            return !(await sharing.GetPlanOperationAsync(project.WorkspaceId, project.Id, planId, token)).IsSuccess
                ? Readiness(project.Id, planId, null, null, [])
                : Readiness(project.Id, planId, null, null, [Wait(null, planId, "issue_association_missing")]);
        if (shared.Count(value => SameIssue(value.Plan.Issue, issue)) != 1)
            return Readiness(project.Id, planId, issue, null, [Wait(issue, planId, "issue_plan_conflict")]);
        var connected = await ConnectAsync(project.WorkspaceId, project.Id, issue, token);
        if (!connected.IsSuccess) return Readiness(project.Id, planId, issue, null, [Wait(issue, planId, connected.ErrorCode!)]);
        var connection = connected.Value!;
        if (!SharedConnectionMatches(connection.Project, pulled.Value!, issue))
            return Readiness(project.Id, planId, issue, null, [Wait(issue, planId, "coding_issue_shared_connection_mismatch")]);
        var native = await ReadIssueAsync(connection, issue, token);
        if (!native.IsSuccess) return Readiness(project.Id, planId, issue, null, [Wait(issue, planId, native.ErrorCode!)]);
        var source = native.Value!; var label = (Valid: source.AssociationValid, Id: source.PlanId);
        var acknowledgmentId = (await sharing.GetPlanOperationAsync(project.WorkspaceId, project.Id, planId, token)).Value?.OperationId;
        var acknowledgment = acknowledgmentId is { } operationId ? await operations.GetAsync(project.WorkspaceId, project.Id, operationId, token) : null;
        var waits = new List<CodingIssueWait>();
        var prerequisites = new List<CodingIssuePrerequisite>();
        if (acknowledgment is not { IsSuccess: true, Value.Status: WorkTaskOperationStatus.Succeeded, Value: { } receipt }
            || receipt.PlanId != planId || !SameRoute(receipt.Route, connection.Route)
            || WorkPlanDefinition.Digest(receipt.Input) != WorkPlanDefinition.Digest(bindings.Acknowledgment(issue, planId, project.Definition.Sharing!.ParticipantId, receipt.Input.ExpectedRevision!)))
            waits.Add(Wait(issue, planId, "intake_publication_pending", source));
        if (!label.Valid || label.Id != planId) waits.Add(Wait(issue, label.Id, "issue_plan_label_conflict", source));
        if (!source.Acknowledged)
            waits.Add(Wait(issue, planId, "participant_acknowledgment_missing", source));
        if (!source.Open) waits.Add(Wait(issue, planId, "issue_not_open", source));
        var dependencies = source.Dependencies;
        if (dependencies.Count > 16) waits.Add(Wait(issue, planId, "dependency_observation_limit", source));
        else foreach (var dependency in dependencies)
        {
            // Native hierarchy is deliberately not converted into a dependency edge.
            var reference = issue with { Tracking = new(dependency.ProviderId, dependency.TargetId), TaskId = dependency.ItemId };
            var upstream = shared.Where(value => SameIssue(value.Plan.Issue, reference)).ToArray();
            WorkPlanId? upstreamId = upstream.Length == 1 ? upstream[0].Plan.PlanId : null;
            var reason = upstream.Length == 0 ? "upstream_plan_missing" : upstream.Length > 1 ? "upstream_plan_conflict"
                : upstreamId == planId ? "upstream_plan_not_distinct" : null;
            if (reason is not null)
            {
                waits.Add(Wait(null, upstreamId, reason, tracking: dependency)); continue;
            }
            var upstreamIssue = upstream[0].Plan.Issue!;
            // Every upstream repository must independently satisfy the protected allowlist and capability policy.
            var access = await ConnectAsync(project.WorkspaceId, project.Id, upstreamIssue, token);
            if (!access.IsSuccess)
            {
                waits.Add(Wait(upstreamIssue, upstreamId, access.ErrorCode!)); continue;
            }
            var observation = await ReadIssueAsync(access.Value!, upstreamIssue, token);
            if (!observation.IsSuccess)
            {
                waits.Add(Wait(upstreamIssue, upstreamId, observation.ErrorCode!)); continue;
            }
            var observed = observation.Value!; var upstreamLabel = (Valid: observed.AssociationValid, Id: observed.PlanId);
            reason = !upstreamLabel.Valid || upstreamLabel.Id != upstreamId ? "upstream_plan_label_conflict"
                : observed.Open ? "upstream_issue_open"
                : !observed.Completed ? "upstream_completion_unconfirmed" : null;
            prerequisites.Add(new(upstreamIssue.Repository, dependency.ItemId, upstreamId!.Value.Value, observed.State, observed.CompletionReason, observed.Revision, reason is null) { Tracking = dependency });
            if (reason is not null) waits.Add(Wait(upstreamIssue, upstreamId, reason, observed));
        }
        // Eligibility is an observation. It never cancels or retries an already admitted local attempt.
        return Readiness(project.Id, planId, issue, source.Revision, waits, prerequisites, WorkPlanDefinition.Digest(connection.Route));
    }
    private Result<CodingIssueReadiness> Readiness(WorkProjectId projectId, WorkPlanId planId, WorkSharingIssueReference? issue,
        string? revision, IReadOnlyList<CodingIssueWait> waits, IReadOnlyList<CodingIssuePrerequisite>? prerequisites = null, string? connectionDigest = null) => Result<CodingIssueReadiness>.Success(new(projectId.Value, planId.Value,
            waits.Count == 0, issue?.Repository, issue?.TaskId, revision, waits, clock.GetUtcNow())
        { Prerequisites = prerequisites ?? [], ConnectionDigest = connectionDigest, Tracking = Identity(issue) });
    private static WorkTrackingItem? Identity(WorkSharingIssueReference? issue) => issue?.Tracking is { } target
        ? new(target.ProviderId, target.TargetId, issue.TaskId) : null;
    private static CodingIssueWait Wait(WorkSharingIssueReference? issue, WorkPlanId? plan, string reason,
        CodingIssueObservation? observation = null, WorkTrackingItem? tracking = null) => new(issue?.Repository ?? "",
            tracking?.ItemId ?? issue?.TaskId ?? "", plan?.Value, reason, observation?.State, observation?.CompletionReason, observation?.Revision)
        { Tracking = tracking ?? Identity(issue) };
    private static bool SameRoute(WorkTaskProviderRoute retained, WorkTaskProviderRoute current) =>
        WorkPlanDefinition.Digest(retained with { Tracking = retained.Tracking is { } original ? original with { WireIntentDigest = null } : null })
            == WorkPlanDefinition.Digest(current with { Tracking = current.Tracking is { } fresh ? fresh with { WireIntentDigest = null } : null });
}

public sealed class CodingIssueAdmissionGate(CodingIssueCoordinationService issues) : IWorkPlanAdmissionGate
{
    public async Task<Result<IReadOnlyList<WorkPlanAdmissionEvidence>>> ObserveAsync(FlowRunScope scope, WorkPlanSnapshot plan,
        WorkPlanRevision revision, WorkTaskId taskId, CancellationToken cancellationToken)
    {
        if (plan.Execution?.ProjectId is not { } project) return Result<IReadOnlyList<WorkPlanAdmissionEvidence>>.Success([]);
        var result = await issues.ReadinessAsync(scope.WorkspaceId, project, plan.Id, cancellationToken);
        if (!result.IsSuccess) return Result<IReadOnlyList<WorkPlanAdmissionEvidence>>.Failure(result.ErrorCode!);
        var readiness = result.Value!;
        if (!readiness.Eligible) return Result<IReadOnlyList<WorkPlanAdmissionEvidence>>.Failure("coding_issue_dependencies_blocked");
        return Result<IReadOnlyList<WorkPlanAdmissionEvidence>>.Success(readiness.IssueId is null ? [] : [new("repository-issue",
            $"{readiness.Repository}#{readiness.IssueId}:{plan.Id}", WorkPlanDefinition.Digest(new { readiness.Tracking, readiness.IssueRevision, readiness.Prerequisites, readiness.ConnectionDigest }), readiness.ObservedAt)]);
    }
}
