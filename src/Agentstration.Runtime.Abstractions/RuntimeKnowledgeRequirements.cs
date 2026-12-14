namespace Agentstration.Runtime.Abstractions;

public sealed record RuntimeKnowledgeOperationSelection(Guid UnitUid, string Name);

public sealed record RuntimeKnowledgeRequirement(
    string Key, bool Required, RuntimeBoundResourceReference? Binding, string? Description = null,
    RuntimeBoundContractReference? Version = null, string? ToolOfferDigest = null,
    IReadOnlyList<RuntimeKnowledgeOperationSelection>? Operations = null, IReadOnlyList<string>? ContextProviders = null);
