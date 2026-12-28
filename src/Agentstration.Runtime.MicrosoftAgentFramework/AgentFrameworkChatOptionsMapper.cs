using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.Runtime.Abstractions;
using Microsoft.Extensions.AI;

namespace Agentstration.Runtime.MicrosoftAgentFramework;

public static class AgentFrameworkChatOptionsMapper
{
    public static ChatOptions Map(ModelChatClientMetadata? model, ModelExecutionOptions? execution)
    {
        var generation = model?.Generation ?? new ModelGenerationOptions();
        var options = new ChatOptions
        {
            ModelId = model?.ModelName,
            Temperature = execution?.Temperature ?? AsFloat(generation.Temperature),
            TopP = AsFloat(execution?.TopP ?? generation.TopP),
            TopK = execution?.TopK ?? generation.TopK,
            MaxOutputTokens = execution?.MaxOutputTokens ?? generation.MaxOutputTokens,
            Seed = execution?.Seed ?? generation.Seed,
            StopSequences = execution?.StopSequences?.ToList() ?? generation.StopSequences?.ToList()
        };
        model?.ApplyOutputOptions(options);
        MapReasoning(options, model?.Reasoning);
        return options;
    }

    private static void MapReasoning(ChatOptions options, ModelReasoningOptions? reasoning)
    {
        if (reasoning is null || reasoning.Mode == ReasoningMode.Automatic) return;
        options.AdditionalProperties ??= [];
        options.AdditionalProperties["reasoning_enabled"] = reasoning.Mode == ReasoningMode.Enabled;
        if (reasoning.Effort is { } effort)
            options.AdditionalProperties["reasoning_effort"] = effort.ToString().ToLowerInvariant();
    }

    private static float? AsFloat(double? value) => value is null ? null : checked((float)value.Value);
}
