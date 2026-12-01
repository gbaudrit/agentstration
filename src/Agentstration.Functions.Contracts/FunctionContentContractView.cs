using System.Text.Json;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Functions.Contracts;

/// <summary>Projects content for inspection, without changing the persisted or executable contract.</summary>
public static class FunctionContentContractView
{
    public static SchemaBindingSnapshot? Content(SchemaBindingSnapshot? contract) => contract?.ArtifactContent ?? contract;
    public static JsonElement? Schema(SchemaBindingSnapshot? contract)
    {
        contract = Content(contract);
        if (contract is null) return null;
        if (!FunctionContentSchemas.IsRecords(contract.Content)) return contract.Content;
        return contract.Content.GetProperty("properties").TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Object ? value : null;
    }
}
