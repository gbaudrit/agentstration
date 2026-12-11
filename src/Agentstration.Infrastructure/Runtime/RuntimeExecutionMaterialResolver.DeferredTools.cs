using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeExecutionMaterialResolver
{
    public async Task<RuntimeToolReference?> ResolveDeferredToolAsync(ResolvedRuntimeAgent agent, CancellationToken cancellationToken)
    {
        if (resources is null) return null;
        RuntimeToolReference? selected = null;
        foreach (var reference in agent.Definition.ToolReferences)
        {
            var address = ToolResourceIdentity.ParseCatalogId(reference.Id);
            var tool = await resources.GetExactAsync<ToolResource>(
                ScopedResourceAddress.Create(reference.ScopeRef, reference.Namespace, ToolResourceKinds.Tool, address.Name), cancellationToken);
            if (tool is null || tool.Value.Uid != reference.Uid || tool.Value.Generation != reference.Generation)
                throw InvalidSelection();
            if (tool.Value.Definition.Execution.Mode != ToolExecutionMode.Deferred) continue;

            if (selected is not null || tool.Value.Definition is not { Enabled: true, RequiresApproval: false }
                || tool.Value.Definition.Provider?.Name != AgentstrationToolProvider.Name
                || !tool.Value.Definition.Metadata.ContainsKey("agentstration.toolPublicationUid"))
                throw new RuntimeExecutionMaterialException("deferred_tool_unavailable",
                    "A direct Agent Run currently supports one deferred published ToolDefinition without an approval requirement.");
            selected = reference;
        }
        return selected;
    }

    private RuntimeDirectAgentExecutionMaterial ResolveDeferredTool(RuntimeWorkerAssignment assignment,
        RuntimeDirectAgentExecutionMaterial material, RuntimeToolReference? pin)
    {
        if (assignment.TransientPayloads || deferredPayloads is null || pin is null)
            throw InvalidSelection();
        var tool = material.Agent.Tools.SingleOrDefault(value => value.Uid == pin.Uid
            && value.Generation == pin.Generation && value.ScopeRef == pin.ScopeRef
            && value.Namespace == pin.Namespace && value.Execution?.Deferred == true && !value.RequiresApproval);
        if (tool is null)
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
        new("deferred_tool_not_authorized", "Deferred execution requires an exact published Tool assigned to the Agent.");
}
