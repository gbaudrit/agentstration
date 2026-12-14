using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Runtime;

public sealed partial class RuntimeExecutionMaterialResolver
{
    public async Task<IReadOnlyList<RuntimeToolReference>> ResolveDeferredToolsAsync(ResolvedRuntimeAgent agent, CancellationToken cancellationToken)
    {
        if (resources is null) return [];
        var selected = new List<RuntimeToolReference>();
        foreach (var reference in agent.Definition.ToolReferences)
        {
            var address = ToolResourceIdentity.ParseCatalogId(reference.Id);
            var tool = await resources.GetExactAsync<ToolResource>(
                ScopedResourceAddress.Create(reference.ScopeRef, reference.Namespace, ToolResourceKinds.Tool, address.Name), cancellationToken);
            if (tool is null || tool.Value.Uid != reference.Uid || tool.Value.Generation != reference.Generation)
                throw InvalidSelection();
            if (tool.Value.Definition.Execution.Mode != ToolExecutionMode.Deferred) continue;

            if (!IsPublishedDeferredTool(tool.Value))
                throw new RuntimeExecutionMaterialException("deferred_tool_unavailable",
                    "A deferred Tool must be a published ToolDefinition.");
            selected.Add(reference);
        }
        return selected;
    }

    private RuntimeDirectAgentExecutionMaterial ResolveDeferredTools(RuntimeWorkerAssignment assignment,
        RuntimeDirectAgentExecutionMaterial material, IReadOnlyList<RuntimeToolReference> pins)
    {
        if (assignment.TransientPayloads || deferredPayloads is null || pins.Count == 0)
            throw InvalidSelection();

        var deferredIds = new List<string>(pins.Count);
        foreach (var pin in pins)
        {
            var tool = material.Agent.Tools.SingleOrDefault(value => value.Uid == pin.Uid
                && value.Generation == pin.Generation && value.ScopeRef == pin.ScopeRef
                && value.Namespace == pin.Namespace && value.Execution?.Deferred == true);
            if (tool is null) throw InvalidSelection();
            deferredIds.Add(tool.Id);
        }

        return material with { DeferredToolIds = deferredIds, DeferredResume = ReadDeferredToolResume(assignment) };
    }

    private RuntimeDeferredToolResume? ReadDeferredToolResume(RuntimeWorkerAssignment assignment)
    {
        if (assignment.DeferredBatch is { Next: null, PreparationKey: null } batch && deferredPayloads is not null)
        {
            var results = batch.Calls.Select(call => new RuntimeDeferredToolResult(call.CallId,
                deferredPayloads.Unprotect(assignment.ExecutionScopeRef, assignment.Id,
                    batch.CheckpointId + "/" + call.Id.ToString("N") + "/result", call.ProtectedResult!))).ToArray();
            return new(batch.CheckpointId, results);
        }

        return null;
    }

    private async Task ValidateWorkflowToolPublicationsAsync(IReadOnlyList<RuntimeExecutionAgentMaterial> agents,
        CancellationToken cancellationToken)
    {
        if (resources is null) throw InvalidSelection();
        foreach (var tool in agents.SelectMany(agent => agent.Tools).Where(tool => tool.Execution?.Deferred == true))
        {
            if (tool is not { ScopeRef: { } scope, Uid: { } uid, Generation: { } generation }) throw InvalidSelection();
            var name = ToolResourceIdentity.ParseCatalogId(tool.Id).Name;
            var stored = await resources.GetExactAsync<ToolResource>(
                ScopedResourceAddress.Create(scope, tool.Namespace, ToolResourceKinds.Tool, name), cancellationToken);
            if (stored?.Value is not { } exact || exact.Uid != uid || exact.Generation != generation || !IsPublishedDeferredTool(exact))
                throw InvalidSelection();
        }
    }

    private static bool IsPublishedDeferredTool(ToolResource tool) => tool.Definition.Enabled
        && tool.Definition.Execution.Mode == ToolExecutionMode.Deferred
        && tool.Definition.Provider?.Name == AgentstrationToolProvider.Name
        && tool.Definition.Metadata.ContainsKey("agentstration.toolPublicationUid");

    private static RuntimeExecutionMaterialException InvalidSelection() =>
        new("deferred_tool_not_authorized", "Deferred execution requires an exact published Tool assigned to the Agent.");
}
