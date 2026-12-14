using System.Text.Json;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Agents;

public sealed record AgentKnowledgeToolPreview(string Name, string? Description, JsonElement InputSchema, JsonElement? OutputSchema, bool RequiresApproval);
public sealed record AgentKnowledgePreview(IReadOnlyCollection<string> ExistingTools, IReadOnlyList<AgentKnowledgeToolPreview> KnowledgeTools,
    IReadOnlyList<string> MandatoryContextProviders);

public interface IAgentKnowledgeBindingValidator
{
    Task<AgentKnowledgePreview> PreviewAsync(IReadOnlyList<RuntimeKnowledgeRequirement> requirements, ResourceScopeRef consumer,
        IReadOnlyCollection<string> independentTools, CancellationToken cancellationToken);
}
