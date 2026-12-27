using System.Globalization;
using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;

namespace Agentstration.Web.FlowDesigner.Components;

internal sealed class FlowInspectorDrafts
{
    private readonly Dictionary<(string Step, string Field), string> invalid = new();

    public event Action? Changed;
    public bool HasInvalidFields => invalid.Count > 0;
    public string? Get(string step, string field) => invalid.GetValueOrDefault((step, field));

    public void Set(string step, string field, string? text)
    {
        if (text is null)
        {
            if (!invalid.Remove((step, field))) return;
        }
        else
        {
            if (Get(step, field) == text) return;
            invalid[(step, field)] = text;
        }
        Changed?.Invoke();
    }

    public void RemoveStep(string step)
    {
        foreach (var key in invalid.Keys.Where(key => key.Step == step).ToArray())
            Set(key.Step, key.Field, null);
    }

    public void Reconcile(FlowGraphDefinition graph)
    {
        foreach (var key in invalid.Keys.ToArray())
        {
            var step = graph.Steps.FirstOrDefault(step => step.Name == key.Step);
            var active = step switch
            {
                ForeachFlowStepDefinition iteration => key.Field switch
                {
                    "source-arguments" => iteration.Source is not null,
                    "source-pages" => iteration.Source?.Mode == FlowCollectionReadMode.Paged,
                    "items-mapping" => iteration.Source is null,
                    _ => true
                },
                AgentFlowStepDefinition agent => agent.Constraints?.Any(rule =>
                    key.Field == $"constraint:{rule.Id}:retries" || key.Field == $"constraint:{rule.Id}:count") == true,
                _ => false
            };
            if (!active) Set(key.Step, key.Field, null);
        }
    }

    public void Clear() => invalid.Clear();

    public static bool WholeNumber(string text, int min, int max) =>
        int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
        && number >= min && number <= max;

    public static bool Json(string text, bool requireObject = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        try
        {
            using var document = JsonDocument.Parse(text);
            return !requireObject || document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
