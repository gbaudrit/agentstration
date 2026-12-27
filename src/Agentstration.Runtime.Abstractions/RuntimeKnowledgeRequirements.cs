using System.Text.Json.Serialization;

namespace Agentstration.Runtime.Abstractions;

public sealed record RuntimeKnowledgeOperationSelection(Guid UnitUid, string Name)
{
    /// <summary>Restricts a following offer to its originally approved release. Never selects a different release.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PinKnowledgeRelease { get; init; }
}

public sealed record RuntimeKnowledgeRequirement(
    string Key, bool Required, RuntimeBoundResourceReference? Binding, string? Description = null,
    RuntimeBoundContractReference? Version = null, string? ToolOfferDigest = null,
    IReadOnlyList<RuntimeKnowledgeOperationSelection>? Operations = null, IReadOnlyList<string>? ContextProviders = null);
