using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeExecutionMaterialResolver
{
    private async Task<RuntimeDirectAgentExecutionMaterial> ResolveDeferredKnowledgeAsync(RuntimeWorkerAssignment assignment,
        RuntimeDirectAgentExecutionMaterial material, CancellationToken cancellationToken)
    {
        if (assignment.TransientPayloads || deferredKnowledge?.Enabled != true || knowledgeTools is null || deferredPayloads is null
            || deferredRequestScopes is null || material.WorkspaceId.Value == Guid.Empty)
            throw new RuntimeExecutionMaterialException("deferred_tool_unavailable", "Deferred Knowledge is unavailable for this Run.");
        var pin = RuntimeDeferredKnowledgeSelection.Read(material.Execution) ?? throw InvalidSelection();
        var owner = ResourceScopeRef.Parse(pin.ScopeRef);
        var tool = material.Agent.Tools.SingleOrDefault(value => value.Uid == pin.ToolUid
            && value.Generation == pin.ToolGeneration && value.ScopeRef == owner && !value.RequiresApproval);
        if (tool is null)
            throw InvalidSelection();
        var caller = new RequestContext(material.PrincipalId, material.TenantId, material.WorkspaceId.Value);
        using var requestScope = (material.LogicalScopeRef ?? material.ScopeRef).Kind switch
        {
            ResourceScopeKind.Instance => deferredRequestScopes.PushInstance(caller),
            ResourceScopeKind.Tenant => deferredRequestScopes.PushTenantAdministration(caller),
            _ => deferredRequestScopes.Push(caller)
        };
        var exposure = await knowledgeTools.GetAsync(new KnowledgeSourceId(pin.Source, tool.Namespace, owner), cancellationToken);
        if (exposure?.Value.Operations.Any(operation => operation.Operation == KnowledgeSourceOperation.StructuredQuery
            && operation.Tool.ScopeRef == owner && (operation.Tool.Namespace ?? default) == tool.Namespace
            && ToolResourceIdentity.CatalogId(tool.Namespace, operation.Tool.Name) == tool.Id) != true)
            throw InvalidSelection();

        var work = assignment.DeferredTool;
        if (work is not null && (work.ToolId != tool.Id || work.ToolUid != tool.Uid || work.ToolGeneration != tool.Generation))
            throw InvalidSelection();
        return material with
        {
            DeferredToolId = tool.Id,
            DeferredResume = work?.ProtectedResult is { } result
                ? new RuntimeDeferredToolResume(work.CheckpointId, work.CallId,
                    deferredPayloads.Unprotect(assignment.ExecutionScopeRef, assignment.Id, work.CheckpointId + "/result", result))
                : null
        };
    }

    private static RuntimeExecutionMaterialException InvalidSelection() =>
        new("deferred_tool_not_authorized", "Deferred Knowledge requires an exact published query_documents Tool assigned to this Agent.");
}
