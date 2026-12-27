using Agentstration.Stores;

namespace Agentstration.Agents;

public sealed record AgentPrivateStoreRequirement(Guid BindingUid, string Key, StoreBindingSelection Target,
    IReadOnlyList<StoreOperationRequirement> Operations, string? KnowledgeKey = null, string? ExpectedModelDigest = null);
