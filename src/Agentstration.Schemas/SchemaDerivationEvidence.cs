using System.Text.Json;
using System.Text.Json.Serialization;

namespace Agentstration.Schemas;

/// <summary>Exact declared input and operation evidence for a newly computed schema, never a published alias.</summary>
public sealed record SchemaDerivationEvidence(string Operation, string InputDefinitionHash, string InputOrigin,
    IReadOnlyList<string> Paths, SchemaContractEvidence? InputSchema = null, SchemaDerivationEvidence? Previous = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Configuration { get; init; }
}
