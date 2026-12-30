using System.Text.Json;
using Agentstration.Schemas;

namespace Agentstration.Flows.Application;

// Worker execution and authoritative path validation must evaluate identical mappings.
public static class FlowTransformEvaluator
{
    public static async Task<JsonElement> ToolArgumentsAsync(FlowStepDefinition step, FlowExecutionContext context,
        CancellationToken cancellationToken)
    {
        var mapping = step switch
        {
            ToolFlowStepDefinition tool => tool.ArgumentsMapping,
            ToolRouteFlowStepDefinition route => route.ArgumentsMapping,
            _ => throw new ArgumentException("Expected a Tool step.", nameof(step))
        };
        return mapping is null ? DefaultToolArguments(step, context.TransitionOutput ?? context.Input)
            : await ResolveJsonAsync(mapping.Value, context, cancellationToken);
    }

    private static JsonElement DefaultToolArguments(FlowStepDefinition step, JsonElement payload)
    {
        if (step is ToolFlowStepDefinition { Tool.InputSchema: { } schema }
            && schema.TryGetProperty("properties", out var properties))
        {
            var business = properties.EnumerateObject().Where(property => property.Name != "outputContract").ToArray();
            if (business.Length == 1) return JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [business[0].Name] = payload });
        }
        return JsonSerializer.SerializeToElement(new { });
    }

    public static async Task<JsonElement> ChildInputAsync(FlowStepDefinition step, FlowExecutionContext context,
        CancellationToken cancellationToken)
    {
        var mapping = step switch
        {
            FlowCallStepDefinition call => call.InputMapping,
            RepeatFlowStepDefinition repeat => repeat.InputMapping,
            _ => throw new ArgumentException("Expected a child Flow step.", nameof(step))
        };
        var input = mapping is null ? context.TransitionOutput ?? context.Input
            : await ResolveJsonAsync(mapping.Value, context, cancellationToken);
        return step is FlowCallStepDefinition { CompositionParameters: { } parameters }
            ? JsonSerializer.SerializeToElement(new { value = input, parameters }) : input;
    }

    public static async Task<JsonElement?> EvaluateAsync(TransformFlowStepDefinition transform,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        var output = transform.Mode.Equals("Expression", StringComparison.OrdinalIgnoreCase)
            ? await EvaluateExpressionAsync(transform.Expression!, context, cancellationToken)
            : transform.Mapping is null
                ? JsonSerializer.SerializeToElement(new { })
                : await ResolveJsonAsync(transform.Mapping.Value, context, cancellationToken);
        DataContracts.Validate(DataContracts.Declared(transform.Schema, $"flow:{context.Execution!.FlowRunId}/step:{transform.Name}/output"),
            output ?? JsonSerializer.SerializeToElement<object?>(null), "transform-output", context.Execution!.FlowRunId, transform.Name);
        return output;
    }

    private static ValueTask<JsonElement?> EvaluateExpressionAsync(string source,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        var parser = new FlowExpressionParser();
        var parsed = parser.Parse(source);
        if (!parsed.IsValid) throw new FlowValidationException("expression_invalid", parsed.Error!);
        return parser.EvaluateAsync(parsed.Expression!, context, cancellationToken);
    }

    public static async Task<JsonElement> ResolveJsonAsync(JsonElement value,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (text.StartsWith("${steps.", StringComparison.Ordinal) && text.EndsWith('}')
                && !text.Contains("==", StringComparison.Ordinal) && !text.Contains("!=", StringComparison.Ordinal)
                && !text.Contains('<') && !text.Contains('>'))
            {
                var parser = new FlowExpressionParser();
                var parsed = parser.Parse(text);
                if (parsed.Expression is { } expression && !parser.Validate(expression, new(context.StepOutputs.Keys.ToArray())).IsValid)
                    throw new DataContractException("data_contract_mapping_unavailable", new("output-mapping",
                        $"flow:{context.Execution?.FlowRunId}/step:{context.Execution?.StepName}/mapping",
                        expression.Body[..Math.Min(expression.Body.Length, 2048)], "step_output_reference",
                        "available step output", "unavailable step output", context.Execution?.FlowRunId,
                        context.Execution?.StepName, "data_contract_mapping_unavailable"));
            }
            return text.StartsWith("${", StringComparison.Ordinal) && text.EndsWith('}')
                ? (await EvaluateExpressionAsync(text, context, cancellationToken))?.Clone()
                    ?? JsonSerializer.SerializeToElement<object?>(null)
                : value.Clone();
        }
        if (value.ValueKind == JsonValueKind.Object)
        {
            var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
                result[property.Name] = await ResolveJsonAsync(property.Value, context, cancellationToken);
            return JsonSerializer.SerializeToElement(result);
        }
        if (value.ValueKind == JsonValueKind.Array)
        {
            var result = new List<JsonElement>();
            foreach (var item in value.EnumerateArray())
                result.Add(await ResolveJsonAsync(item, context, cancellationToken));
            return JsonSerializer.SerializeToElement(result);
        }
        return value.Clone();
    }
}
