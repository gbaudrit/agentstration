using Agentstration.Bootstrap.Contracts;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Web.Components.Bootstrap;

public sealed record BootstrapApplicationProgressRow(BootstrapPlannedResource Resource, BootstrapAppliedResource? Result, ProgressStepStatus Status)
{
    public bool IsCurrent { get; init; }
    public BootstrapDeclarativeStep? JournalStep { get; init; }
    internal BootstrapDeclarativeActionKind? CommittedAction { get; init; }
    internal bool IsProcessed => Result is not null || CommittedAction is not null;
}
internal sealed record BootstrapApplicationProgressGroup(string Id, string Kind, IReadOnlyList<BootstrapApplicationProgressRow> Rows);

internal static class BootstrapApplicationProgressModel
{
    public static IReadOnlyList<BootstrapApplicationProgressGroup> Groups(BootstrapApplicationResource application)
    {
        var definition = application.Definition;
        if (definition.DeclarativeExecution is { } execution)
            return GroupRows(DeclarationRows(execution));

        var results = definition.Resources.ToDictionary(row => (row.Profile, row.Location));
        var plan = definition.ResourcePlan.Count > 0 ? definition.ResourcePlan
            : definition.Resources.Select(row => new BootstrapPlannedResource(row.Profile, row.Location, row.Kind, row.Name))
                .Concat(definition.CurrentResource is { } current ? [new(current.Profile, current.Location, current.Kind, current.Name)] : [])
                .DistinctBy(row => (row.Profile, row.Location)).ToArray();
        (string Profile, string Location)? focus = definition.CurrentResource is { } activeResource ? (activeResource.Profile, activeResource.Location)
            : definition.Status == BootstrapApplicationStatus.Running && definition.Resources.LastOrDefault() is { } last ? (last.Profile, last.Location) : null;
        return GroupRows(plan.Select(resource =>
        {
            results.TryGetValue((resource.Profile, resource.Location), out var result);
            var state = result is not null ? result.Disposition switch
            {
                BootstrapResourceDisposition.Create or BootstrapResourceDisposition.Skip => ProgressStepStatus.Succeeded,
                _ => ProgressStepStatus.Failed
            } : definition.CurrentResource is { } active && active.Profile == resource.Profile && active.Location == resource.Location ? ProgressStepStatus.Running
                : definition.Status == BootstrapApplicationStatus.Running ? ProgressStepStatus.Pending
                : definition.Status == BootstrapApplicationStatus.Cancelled ? ProgressStepStatus.Cancelled : ProgressStepStatus.Interrupted;
            return new BootstrapApplicationProgressRow(resource, result, state)
            { IsCurrent = state == ProgressStepStatus.Failed || focus is { } focused && focused.Profile == resource.Profile && focused.Location == resource.Location };
        }));
    }

    private static IEnumerable<BootstrapApplicationProgressRow> DeclarationRows(BootstrapDeclarativeExecution execution)
    {
        var current = execution.Steps.FirstOrDefault(step => step.State is BootstrapDeclarativeStepState.Running
            or BootstrapDeclarativeStepState.AwaitingProvider or BootstrapDeclarativeStepState.AwaitingApproval
            or BootstrapDeclarativeStepState.Uncertain or BootstrapDeclarativeStepState.Failed or BootstrapDeclarativeStepState.Blocked)?.Id;
        current ??= execution.Steps.LastOrDefault(step => step.State is BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained)?.Id;
        var steps = execution.Steps.ToDictionary(step => step.Id, StringComparer.Ordinal);
        foreach (var action in execution.ApprovedPlan.Actions)
        {
            if (action.Resource is not { } address || !steps.TryGetValue(action.Id, out var step)) continue;
            var profile = action.Reasons.FirstOrDefault(reason => reason.StartsWith("profile:", StringComparison.Ordinal))?["profile:".Length..] ?? string.Empty;
            var resource = new BootstrapPlannedResource(profile, action.Manifest?.ManifestPath ?? action.Id, address.Kind, address.Name);
            var disposition = step.State switch
            {
                BootstrapDeclarativeStepState.Committed when action.Kind is not (BootstrapDeclarativeActionKind.Update
                    or BootstrapDeclarativeActionKind.Unlist or BootstrapDeclarativeActionKind.Delete)
                    => BootstrapResourceDisposition.Create,
                BootstrapDeclarativeStepState.Retained => BootstrapResourceDisposition.Skip,
                BootstrapDeclarativeStepState.AwaitingApproval => BootstrapResourceDisposition.Conflict,
                BootstrapDeclarativeStepState.Failed or BootstrapDeclarativeStepState.Blocked => BootstrapResourceDisposition.Failed,
                _ => (BootstrapResourceDisposition?)null
            };
            var result = disposition is { } outcome ? new BootstrapAppliedResource(profile, resource.Location, address.Kind, address.Name, outcome, step.Code) : null;
            var state = step.State switch
            {
                BootstrapDeclarativeStepState.Committed or BootstrapDeclarativeStepState.Retained => ProgressStepStatus.Succeeded,
                BootstrapDeclarativeStepState.Running => ProgressStepStatus.Running,
                BootstrapDeclarativeStepState.Failed or BootstrapDeclarativeStepState.Blocked => ProgressStepStatus.Failed,
                BootstrapDeclarativeStepState.AwaitingApproval or BootstrapDeclarativeStepState.AwaitingProvider or BootstrapDeclarativeStepState.Uncertain => ProgressStepStatus.Interrupted,
                BootstrapDeclarativeStepState.Cancelled => ProgressStepStatus.Cancelled,
                _ => ProgressStepStatus.Pending
            };
            yield return new(resource, result, state)
            {
                IsCurrent = step.Id == current,
                JournalStep = step,
                CommittedAction = step.State == BootstrapDeclarativeStepState.Committed ? action.Kind : null
            };
        }
    }

    private static IReadOnlyList<BootstrapApplicationProgressGroup> GroupRows(IEnumerable<BootstrapApplicationProgressRow> input)
    {
        var groups = new List<BootstrapApplicationProgressGroup>();
        List<BootstrapApplicationProgressRow>? rows = null;
        foreach (var row in input)
        {
            var resource = row.Resource;
            if (groups.Count == 0 || groups[^1].Kind != resource.Kind || groups[^1].Rows[0].Resource.Profile != resource.Profile)
            {
                rows = [];
                groups.Add(new(resource.Profile + "/" + resource.Location, resource.Kind, rows));
            }
            rows!.Add(row);
        }
        return groups;
    }

    public static ProgressStepStatus Status(IEnumerable<BootstrapApplicationProgressRow> rows)
    {
        var states = rows.Select(row => row.Status).ToArray();
        return states.Contains(ProgressStepStatus.Failed) ? ProgressStepStatus.Failed
            : states.Contains(ProgressStepStatus.Running) ? ProgressStepStatus.Running
            : states.All(state => state == ProgressStepStatus.Succeeded) ? ProgressStepStatus.Succeeded
            : rows.Any(row => row.IsCurrent) && states.Contains(ProgressStepStatus.Pending) ? ProgressStepStatus.Running
            : states.Contains(ProgressStepStatus.Cancelled) ? ProgressStepStatus.Cancelled
            : states.Contains(ProgressStepStatus.Interrupted) ? ProgressStepStatus.Interrupted : ProgressStepStatus.Pending;
    }
}
