using System.Text.Json;
using System.Text.Json.Serialization;
using Agentstration.DataSources.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;

namespace Agentstration.Knowledge.Contracts;

public sealed record KnowledgeOperationToolReference(ScopedResourceAddress Address, Guid Uid, long Generation,
    ScopedResourceAddress Provider, Guid ProviderUid, long ProviderGeneration, string ExternalId);

public sealed record KnowledgeToolExecution(bool Deferred, TimeSpan AttemptTimeout, TimeSpan TotalTimeout);

public sealed record KnowledgeUnitToolContract(KnowledgeOperationToolReference Source, string MappingDigest, JsonElement CallerSchema,
    JsonElement? OutputSchema, string Label, string? Description, bool RequiresApproval, StoreProfileVersionReference? StoreProfile,
    KnowledgeToolExecution Execution)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataSourceSnapshotTool? Snapshot { get; init; }
}

public sealed record KnowledgeUnitToolOffer(Guid UnitUid, string UnitKey, StoreOperationRequirement Operation,
    string Name, string? Description, KnowledgeUnitToolContract Contract)
{
    // Review-only display value. Persist the original unit key and reviewed suffix.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QualifiedName { get; init; }
}

public static class KnowledgeToolNames
{
    public const string ListSnapshots = "list_snapshots";

    public static bool OffersDiscovery(KnowledgeVersionResource version, string unit, Guid sourceUid) =>
        version.Manifest?.Operations.Any(operation => operation.Unit == unit && operation.Discovery &&
            operation.Tools.Any(tool => tool.Discovery) && version.Components?.Any(component =>
                component.Unit == unit && component.Query == operation.Query && component.SourceUid == sourceUid) == true) == true;

    public static string Normalize(string value) => string.Concat(value.Select(character =>
        char.IsAsciiLetterOrDigit(character) ? char.ToLowerInvariant(character) : '_'));

    public static string Qualify(string unit, string name) => $"{Normalize(unit)}_{name}";

    public static bool ValidSelection(IEnumerable<(string Unit, string Name)> selection)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (unit, name) in selection)
        {
            if (string.IsNullOrEmpty(unit) || !ValidName(name)) return false;
            var qualified = Qualify(unit, name);
            // Reserve at least one character and the separator for an Agent requirement.
            if (qualified.Length > 62 || !names.Add(qualified)) return false;
        }
        return true;
    }

    public static bool ValidName(string value) => value is { Length: > 0 and <= 64 } && char.IsAsciiLetter(value[0])
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-');
}

public sealed record KnowledgeToolOfferReview(string ProposalDigest, IReadOnlyList<KnowledgeToolOfferChoice> Operations);
public sealed record KnowledgeToolOfferChoice(Guid UnitUid, StoreOperationRequirement Operation, string? Name = null, string? Description = null);

public sealed record KnowledgeToolOfferProposal(Guid BindingUid, long BindingGeneration, KnowledgeVersionReference Version,
    string Digest, IReadOnlyList<KnowledgeUnitToolOffer> Operations, IReadOnlyList<string> Unavailable);

public sealed record KnowledgeToolOfferPublication(string Digest, long BindingGeneration, KnowledgeVersionReference Version,
    DateTimeOffset PublishedAt, IReadOnlyList<KnowledgeUnitToolOffer> Operations);
