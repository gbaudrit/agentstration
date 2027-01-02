using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.ResourceGraph.Contracts;

/// <summary>Native reference intent, not a substitute for an immutable physical pin.</summary>
public sealed record ResourceGraphReference(ResourceReference Resource, string? Version = null,
    string? Output = null, string? ProducerKind = null, Guid? Uid = null, long? Generation = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResourceGraphTypePin? TypePin { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InConsumerScope { get; init; }
}

public sealed record ResourceGraphTypePin(string? SchemaDigest, string? ContractDigest);

public sealed record ResourceGraphRequirement(string Name, string Description, string TargetKind, string SourceField)
{
    public int Minimum { get; init; } = 1;
    public int? Maximum { get; init; } = 1;
    public bool OrdersApplication { get; init; } = true;
    /// <summary>A supplied native selector whose physical target is resolved by the owning family boundary.</summary>
    public JsonElement? ExternalSelector { get; init; }
    public IReadOnlyList<ResourceGraphReference> References { get; init; } = [];
}

public sealed record ResourceGraphOutput(string Name, string Kind);

public sealed record ResourceGraphDescription(IReadOnlyList<ResourceGraphRequirement> Requirements)
{
    public IReadOnlyList<ResourceGraphOutput> Outputs { get; init; } = [];
    public IReadOnlyList<string> Publications { get; init; } = [];
    public IReadOnlyDictionary<string, ResourceGraphTypePin> TypePublications { get; init; } =
        new Dictionary<string, ResourceGraphTypePin>(StringComparer.Ordinal);
}

/// <summary>Implemented by a family. Only explicit native fields are described or bound.</summary>
public interface IResourceGraphFamily
{
    string Kind { get; }
    ResourceGraphDescription Describe(JsonElement nativeDefinition);
    JsonElement Bind(JsonElement nativeDefinition, string requirement, ResourceGraphReference target);
}

public sealed record ResourceGraphEvidence(Guid Uid,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Generation,
    string? ETag = null, string? Version = null);

/// <summary>Metadata already verified by the consumer's existing authorization/resolution boundary.</summary>
public sealed record ResourceGraphExternalTarget(ScopedResourceAddress Address, ResourceGraphEvidence Evidence,
    IReadOnlyList<string> Publications)
{
    /// <summary>Physical address of the proven revision when lookup uses a separate logical definition address.</summary>
    public ScopedResourceAddress? PublicationAddress { get; init; }
}

public sealed record ResourceGraphLookup(ScopedResourceAddress Consumer, string TargetKind,
    ResourceGraphReference Reference, IReadOnlyList<ResourceScopeRef> VisibleScopes);

public interface IResourceGraphExternalResolver
{
    // Missing and denied targets must be indistinguishable. Never return privileged inventory.
    Task<ResourceGraphExternalTarget?> ResolveAsync(ResourceGraphLookup lookup, CancellationToken cancellationToken);
}

public enum ResourceGraphBindingState { Declared, Persisted, DeferredOutput, UnverifiedExternal, Unavailable, Invalid }

public sealed record ResourceGraphIssue(ScopedResourceAddress Resource, string Requirement, string Description,
    string ExpectedKind, string SourceField, string Code, bool BlocksApplication = true);

public sealed record ResourceGraphBinding(ScopedResourceAddress Source, string Requirement, string TargetId,
    ResourceGraphBindingState State, bool OrdersApplication)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ResourceGraphEvidence? Evidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ScopedResourceAddress? TargetAddress { get; init; }
}

public sealed record ResourceGraphValidation(IReadOnlyList<ResourceGraphBinding> Bindings, IReadOnlyList<ResourceGraphIssue> Issues)
{
    public bool IsValid => Issues.All(issue => !issue.BlocksApplication);
}
