using System.Text.Json;

namespace Agentstration.Knowledge.Contracts;

public static class KnowledgeDefinitionSemantics
{
    public static ProjectionDefinition ExecutionDefinition(ProjectionDefinition value) => value with
    {
        DisplayName = string.Empty,
        Description = null,
        DataSources = value.DataSources.Select(binding => binding with { Description = null }).ToArray()
    };

    public static bool ExecutionEquals(ProjectionDefinition left, ProjectionDefinition right) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(ExecutionDefinition(left)),
            JsonSerializer.SerializeToElement(ExecutionDefinition(right)));
}
