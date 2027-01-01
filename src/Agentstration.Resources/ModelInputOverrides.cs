using System.Text.Json.Serialization;

namespace Agentstration.Resources;

/// <summary>Temporary exclusions for a single execution and its child executions.</summary>
public sealed record ModelInputOverrides
{
    public IReadOnlyList<string> DisabledProcessors { get; init; } = [];
    public IReadOnlyList<string> DisabledRules { get; init; } = [];

    [JsonIgnore]
    public bool HasExclusions => DisabledProcessors is not { Count: 0 } || DisabledRules is not { Count: 0 };
}

public sealed record ModelInputOverrideOption(string Id, string? DisplayName, bool IsRule, bool Required);

public sealed record ModelInputOverrideCatalog(ResourceScopeRef Scope, IReadOnlyList<ModelInputOverrideOption> Options);

public interface IModelInputOverrideAdmission
{
    Task<ModelInputOverrides?> AdmitAsync(ModelInputOverrides? requested, ExactExecutionScope execution,
        ResourceScopeRef policyScope, bool delegated, CancellationToken cancellationToken);
}

public sealed class ModelInputOverrideException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
