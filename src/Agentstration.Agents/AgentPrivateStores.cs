using Agentstration.Stores;

namespace Agentstration.Agents;

public sealed record AgentPrivateStoreRequirement(Guid BindingUid, string Key, StoreBindingSelection Target,
    IReadOnlyList<StoreOperationRequirement> Operations, string? KnowledgeKey = null, string? ExpectedModelDigest = null)
{
    public string ToolName(string operation) => ToolName(Key, KnowledgeKey, operation);

    public static string ToolName(string key, string? knowledgeKey, string operation)
    {
        var prefix = knowledgeKey is null ? key : $"{knowledgeKey}_{key}";
        var suffix = string.Concat(operation.Select(character =>
            char.IsAsciiLetterOrDigit(character) ? char.ToLowerInvariant(character) : '_'));
        return $"{prefix}_{suffix}";
    }
}
