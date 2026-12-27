using System.Text.Json;

namespace Agentstration.Knowledge.Contracts;

public static class KnowledgeDefinitionSemantics
{
    private static readonly JsonElement EmptyParameters = JsonSerializer.SerializeToElement(new { });

    public static JsonElement AcquisitionParameters(JsonElement? parameters) => parameters ?? EmptyParameters;

    public static ProjectionDefinition Normalize(ProjectionDefinition value) => value with
    {
        DataSources = value.DataSources.Select(binding => binding with
        {
            AcquisitionParameters = AcquisitionParameters(binding.AcquisitionParameters)
        }).ToArray()
    };

    public static ProjectionDefinition ExecutionDefinition(ProjectionDefinition value) => value with
    {
        DisplayName = string.Empty,
        Description = null,
        DataSources = value.DataSources.Select(binding => binding with
        {
            Description = null,
            AcquisitionParameters = AcquisitionParameters(binding.AcquisitionParameters)
        }).ToArray()
    };

    public static bool ExecutionEquals(ProjectionDefinition left, ProjectionDefinition right) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(ExecutionDefinition(left)),
            JsonSerializer.SerializeToElement(ExecutionDefinition(right)));
}
