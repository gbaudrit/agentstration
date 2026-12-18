namespace Agentstration.Flows;

public static class FlowRunRelationships
{
    public static IEnumerable<string> AttachedChildren(FlowStepRun step) => step.ChildFlowRunIds
        .Append(step.ChildFlowRunId).Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct(StringComparer.Ordinal);

    public static bool IsAttachedChild(FlowRun parent, string stepName, FlowRun child) =>
        child.ParentFlowRunId == parent.Id
        && child.Scope.PrincipalId == parent.Scope.PrincipalId && child.Scope.TenantId == parent.Scope.TenantId
        && child.Scope.WorkspaceId == parent.Scope.WorkspaceId && child.Scope.AccessScopeRef == parent.Scope.AccessScopeRef
        && (child.RootFlowRunId == (parent.RootFlowRunId ?? parent.Id) && child.NestingDepth == parent.NestingDepth + 1
            || parent.AuthorityCoordinated && child.CausalParentStepName == stepName && child.RootFlowRunId is null && child.NestingDepth == 0);
}
