using Agentstration.Flows;
using Agentstration.Web.FlowDesigner.Diagramming;

namespace Agentstration.Web.FlowDesigner.State;

internal static partial class FlowGraphAutoLayout
{
    private readonly record struct LaneSpacing(double StepGap, double ProcessGap, double BodyStart, double BodyGap, double Origin);

    public static IReadOnlyDictionary<string, FlowNodePosition> Arrange(FlowGraphDefinition graph, bool vertical)
    {
        // Reserve room for the Designer's ports and labels, including a card between lanes for failures.
        const double across = FlowDiagramNode.RenderedWidth + 128;
        const double down = FlowDiagramNode.RenderedHeight + 112;
        var spacing = vertical
            ? new LaneSpacing(down + 64, 2 * down, 2 * across, across, Margin)
            : new LaneSpacing(across, 2 * across, 2 * down, down, Margin);
        return Arrange(graph, vertical, spacing, out _);
    }

    public static IReadOnlyDictionary<string, FlowNodePosition> ArrangePreview(
        FlowGraphDefinition graph, bool vertical, out IReadOnlySet<string> returns)
        => Arrange(graph, vertical, vertical
            ? new LaneSpacing(180, 360, 480, 310, 0)
            : new LaneSpacing(320, 560, 280, 165, 0), out returns);

    private static IReadOnlyDictionary<string, FlowNodePosition> Arrange(
        FlowGraphDefinition graph, bool vertical, LaneSpacing spacing, out IReadOnlySet<string> returns)
    {
        var owners = graph.Steps.Where(step => step.Region() is not null)
            .ToDictionary(step => step.Name, step => step.Region()!.Key, StringComparer.Ordinal);
        var feedback = graph.Transitions.Where(edge => owners.ContainsKey(edge.ToStep)
                && FlowProcessGraph.ResolveTargetInput(graph, edge) == FlowProcessGraph.ProcessResultInput)
            .Select(edge => edge.Id).ToHashSet(StringComparer.Ordinal);
        if (feedback.Count == 0)
        {
            returns = feedback;
            return ArrangeLayers(graph, vertical);
        }

        // Result edges close a process. They must be drawn, but never increase its owner's rank.
        var forward = graph with { Transitions = graph.Transitions.Where(edge => !feedback.Contains(edge.Id)).ToArray() };
        var lanes = TryArrangeLanes(forward, owners, vertical, spacing);
        returns = lanes is null ? new HashSet<string>(StringComparer.Ordinal) : feedback;
        return lanes ?? ArrangeLayers(forward, vertical);
    }

    private static Dictionary<string, FlowNodePosition>? TryArrangeLanes(
        FlowGraphDefinition graph, Dictionary<string, string> owners, bool vertical, LaneSpacing spacing)
    {
        // Keep a sequential workflow on one axis. Each linear process runs on the other.
        // Branching or nested workflows use the general layered layout instead.
        var errors = graph.Steps.OfType<OutputFlowStepDefinition>()
            .Where(output => output.Outcome == FlowOutputOutcome.Error)
            .Select(output => output.Name).ToHashSet(StringComparer.Ordinal);
        var outgoing = graph.Transitions.Where(edge => !errors.Contains(edge.ToStep))
            .ToLookup(edge => edge.FromStep, StringComparer.Ordinal);
        var (stepGap, processGap, bodyStart, bodyGap, origin) = spacing;
        var lanes = new Dictionary<string, (double Axis, double Depth)>(StringComparer.Ordinal);
        var pending = new Queue<(string Name, double Axis, double Depth)>();
        pending.Enqueue((graph.EntryStep, 0, 0));
        while (pending.TryDequeue(out var current))
        {
            if (!lanes.TryAdd(current.Name, (current.Axis, current.Depth))) return null;
            var owner = owners.TryGetValue(current.Name, out var process);
            if (owner && current.Depth != 0) return null;
            var links = outgoing[current.Name];
            if (links.Count(edge => edge.Event != process) > 1) return null;
            foreach (var edge in links)
            {
                if (owner && edge.Event == process)
                    pending.Enqueue((edge.ToStep, current.Axis, bodyStart));
                else if (current.Depth > 0)
                    pending.Enqueue((edge.ToStep, current.Axis, current.Depth + bodyGap));
                else
                {
                    var gap = owner && owners.ContainsKey(edge.ToStep) ? processGap : stepGap;
                    pending.Enqueue((edge.ToStep, current.Axis + gap, 0));
                }
            }
        }

        // A shared failure output fits between adjacent processes, clear of the main path.
        foreach (var error in errors)
        {
            var sources = graph.Transitions.Where(edge => edge.ToStep == error).Select(edge => edge.FromStep).ToArray();
            if (sources.Length == 0 || sources.Any(name => !lanes.ContainsKey(name))) return null;
            var axes = sources.Select(name => lanes[name].Axis).Distinct().Order().ToArray();
            if (axes.Length > 2) return null;
            var axis = axes.Length == 1 ? axes[0] + processGap / 2 : (axes[0] + axes[1]) / 2;
            if (owners.Keys.Any(name => lanes.TryGetValue(name, out var lane) && Math.Abs(lane.Axis - axis) < processGap / 2))
                return null;
            if (!lanes.TryAdd(error, (axis, bodyStart / 2))) return null;
        }

        if (graph.Steps.Any(step => !lanes.ContainsKey(step.Name)) || lanes.Values.Distinct().Count() != lanes.Count)
            return null;
        return lanes.ToDictionary(pair => pair.Key, pair => vertical
            ? new FlowNodePosition(origin + pair.Value.Depth, origin + pair.Value.Axis)
            : new FlowNodePosition(origin + pair.Value.Axis, origin + pair.Value.Depth), StringComparer.Ordinal);
    }
}
