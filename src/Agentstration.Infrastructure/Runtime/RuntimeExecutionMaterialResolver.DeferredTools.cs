using Agentstration.Agents;
using Agentstration.Infrastructure.Knowledge;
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
        if (knowledge is not null)
        {
            try { selected.AddRange(await knowledge.DeferredBoundToolsAsync(agent, cancellationToken)); }
            catch (AgentDefinitionValidationException exception)
            { throw new RuntimeExecutionMaterialException(exception.Code, exception.Message); }
        }
        return selected;
    }

    private RuntimeDirectAgentExecutionMaterial ResolveDeferredTools(RuntimeWorkerAssignment assignment,
        RuntimeDirectAgentExecutionMaterial material, IReadOnlyList<RuntimeToolReference> pins)
    {
        if (assignment.TransientPayloads || deferredPayloads is null || pins.Count == 0)
            throw InvalidSelection();

        var deferredIds = ResolvePinnedToolIds(material.Agent, pins);
        return material with { DeferredToolIds = deferredIds, DeferredResume = ReadDeferredToolResume(assignment) };
    }

    private static IReadOnlyList<string> ResolvePinnedToolIds(RuntimeExecutionAgentMaterial agent,
        IReadOnlyList<RuntimeToolReference> pins)
    {
        var deferredIds = new List<string>(pins.Count);
        foreach (var pin in pins)
        {
            var knowledgeTool = pin.Id.StartsWith(RuntimeKnowledgeAdmission.DeferredReferencePrefix, StringComparison.Ordinal);
            var tool = agent.Tools.SingleOrDefault(value => value.Uid == pin.Uid
                && value.Generation == pin.Generation && value.ScopeRef == pin.ScopeRef
                && value.Namespace == pin.Namespace
                && (knowledgeTool
                    ? (value.RequiresBoundApproval || value.KnowledgeDataSource is not null && value.Execution?.Deferred == true)
                        && RuntimeKnowledgeAdmission.DeferredReferencePrefix + value.Name == pin.Id
                    : value.Execution?.Deferred == true && value.Id == pin.Id));
            if (tool is null) throw InvalidSelection();
            deferredIds.Add(tool.Id);
        }

        if (agent.Tools.Any(tool => tool.RequiresBoundApproval && !deferredIds.Contains(tool.Id, StringComparer.Ordinal)))
            throw InvalidSelection();

        return deferredIds;
    }

    private RuntimeDeferredToolResume? ReadDeferredToolResume(RuntimeWorkerAssignment assignment)
    {
        if (assignment.DeferredBatch is { Next: null, PreparationKey: null } batch && deferredPayloads is not null)
        {
            var results = batch.Calls.Select(call => new RuntimeDeferredToolResult(call.CallId,
                deferredPayloads.Unprotect(assignment.ExecutionScopeRef, assignment.Id,
                    batch.CheckpointId + "/" + call.Id.ToString("N") + "/result", call.ProtectedResult!))
            { OutcomeCode = call.OutcomeCode }).ToArray();
            return new(batch.CheckpointId, results);
        }

        return null;
    }

    private async Task ValidateWorkflowToolPublicationsAsync(IReadOnlyList<RuntimeExecutionAgentMaterial> agents,
        CancellationToken cancellationToken)
    {
        if (resources is null) throw InvalidSelection();
        foreach (var tool in agents.SelectMany(agent => agent.Tools)
                     .Where(tool => tool.Execution?.Deferred == true && !(tool.RequiresBoundApproval && tool.BoundExposure is not null)))
        {
            if (tool is not { ScopeRef: { } scope, Uid: { } uid, Generation: { } generation }) throw InvalidSelection();
            var name = tool.CanonicalToolId ?? ToolResourceIdentity.ParseCatalogId(tool.Id).Name;
            var stored = await resources.GetExactAsync<ToolResource>(
                ScopedResourceAddress.Create(scope, tool.Namespace, ToolResourceKinds.Tool, name), cancellationToken);
            if (stored?.Value is not { } exact || exact.Uid != uid || exact.Generation != generation
                || !IsAuthorizedDeferredSource(tool, exact))
                throw InvalidSelection();
        }
    }

    private static bool IsAuthorizedDeferredSource(RuntimeExecutionToolMaterial tool, ToolResource exact) =>
        tool.KnowledgeDataSource switch
        {
            null => IsPublishedDeferredTool(exact),
            { Operation: "acquire" } target => target.ReviewedDigest is not null && KnowledgeAcquireTool.Matches(exact),
            _ => IsPublishedInternalTool(exact)
        };

    private static bool IsPublishedDeferredTool(ToolResource tool) => tool.Definition.Execution.Mode == ToolExecutionMode.Deferred
        && IsPublishedInternalTool(tool);

    private static bool IsPublishedInternalTool(ToolResource tool) => tool.Definition.Enabled
        && tool.Definition.Provider?.Name == AgentstrationToolProvider.Name
        && tool.Definition.Metadata.ContainsKey("agentstration.toolPublicationUid");

    private static RuntimeExecutionMaterialException InvalidSelection() =>
        new("deferred_tool_not_authorized", "Deferred execution requires an exact published Tool assigned to the Agent.");
}
