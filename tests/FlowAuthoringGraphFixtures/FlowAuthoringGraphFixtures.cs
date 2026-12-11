using System.Text.Json;
using Agentstration.Flows;

namespace Agentstration.TestFixtures;

internal static class FlowAuthoringGraphFixtures
{
    internal static FlowGraphDefinition Graph(FlowCallStepDefinition? call = null)
    {
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { article = new { type = "string" } } });
        var steps = new List<FlowStepDefinition> { new InputFlowStepDefinition { Name = "input", Schema = schema } };
        if (call is not null) steps.Add(call);
        steps.Add(new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement(new { result = call is null ? "${input.article}" : $"${{steps.{call.Name}.output}}" }) });
        if (call is not null) steps.Add(new OutputFlowStepDefinition { Name = "error", Outcome = FlowOutputOutcome.Error });
        var transitions = call is null
            ? new[] { new FlowTransitionDefinition("input-output", "input", "completed", "output") }
            : new[]
            {
                new FlowTransitionDefinition("input-call", "input", "completed", call.Name),
                new FlowTransitionDefinition("call-output", call.Name, "completed", "output"),
                new FlowTransitionDefinition("call-error", call.Name, "error", "error")
            };
        return new FlowGraphDefinition { EntryStep = "input", InputSchema = schema, OutputSchema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { result = new { } } }), Steps = steps, Transitions = transitions };
    }

    internal static FlowGraphDefinition RepeatGraph(int maximumIterations, string childFlowName = "chunk-reader") => new()
    {
        EntryStep = "input",
        Steps =
        [
            new InputFlowStepDefinition { Name = "input" },
            new RepeatFlowStepDefinition
            {
                Name = "read",
                Flow = new(childFlowName, FlowCallVersionStrategy.Exact, "1.0.0"),
                InputMapping = JsonSerializer.SerializeToElement(new { offset = "${input.offset}" }),
                NextInputMapping = JsonSerializer.SerializeToElement(new { offset = "${steps.read.output.nextOffset}" }),
                Until = "${steps.read.output.endOfContent == true}",
                MaximumIterations = maximumIterations
            },
            new OutputFlowStepDefinition { Name = "output", OutputMapping = JsonSerializer.SerializeToElement("${steps.read.output}") }
        ],
        Transitions =
        [
            new("input-read", "input", "completed", "read"),
            new("read-output", "read", "completed", "output")
        ]
    };
}
