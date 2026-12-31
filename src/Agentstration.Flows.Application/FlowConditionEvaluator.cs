using System.Text.Json;

namespace Agentstration.Flows.Application;

public static class FlowConditionEvaluator
{
    public static async Task<bool> EvaluateAsync(ConditionFlowStepDefinition condition,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        if (condition.Mode.Equals("Advanced", StringComparison.OrdinalIgnoreCase))
            return (await EvaluateExpressionAsync(condition.Expression!, context, cancellationToken))?.ValueKind
                == JsonValueKind.True;
        var left = condition.Left?.StartsWith("${", StringComparison.Ordinal) == true
            ? await EvaluateExpressionAsync(condition.Left, context, cancellationToken)
            : JsonSerializer.SerializeToElement(condition.Left);
        var leftText = left?.ToString() ?? string.Empty;
        var right = condition.Right;
        return condition.Operator.ToLowerInvariant() switch
        {
            "equals" => string.Equals(leftText, right, StringComparison.OrdinalIgnoreCase),
            "not equals" => !string.Equals(leftText, right, StringComparison.OrdinalIgnoreCase),
            "contains" => leftText.Contains(right ?? string.Empty, StringComparison.OrdinalIgnoreCase),
            "starts with" => leftText.StartsWith(right ?? string.Empty, StringComparison.OrdinalIgnoreCase),
            "ends with" => leftText.EndsWith(right ?? string.Empty, StringComparison.OrdinalIgnoreCase),
            "greater than" => Compare(leftText, right) > 0,
            "greater than or equal" => Compare(leftText, right) >= 0,
            "less than" => Compare(leftText, right) < 0,
            "less than or equal" => Compare(leftText, right) <= 0,
            "is empty" => string.IsNullOrEmpty(leftText),
            "is not empty" => !string.IsNullOrEmpty(leftText),
            _ => throw new FlowValidationException("condition_operator_unsupported",
                $"Condition operator '{condition.Operator}' is not supported.")
        };
    }

    private static int Compare(string left, string? right)
    {
        if (decimal.TryParse(left, System.Globalization.NumberStyles.Number,
            System.Globalization.CultureInfo.InvariantCulture, out var leftNumber)
            && decimal.TryParse(right, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var rightNumber))
            return leftNumber.CompareTo(rightNumber);
        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static ValueTask<JsonElement?> EvaluateExpressionAsync(string source,
        FlowExecutionContext context, CancellationToken cancellationToken)
    {
        var parser = new FlowExpressionParser();
        var parsed = parser.Parse(source);
        if (!parsed.IsValid) throw new FlowValidationException("expression_invalid", parsed.Error!);
        return parser.EvaluateAsync(parsed.Expression!, context, cancellationToken);
    }
}
