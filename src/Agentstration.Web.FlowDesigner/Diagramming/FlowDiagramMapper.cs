using Agentstration.Flows;
using Agentstration.Web.FlowDesigner.State;
using Blazor.Diagrams.Core.Geometry;
using Blazor.Diagrams.Core.Models;
using Blazor.Diagrams.Core.PathGenerators;
using Blazor.Diagrams.Core.Routers;

namespace Agentstration.Web.FlowDesigner.Diagramming;

public sealed class FlowDiagramNode : NodeModel
{
    public const double RenderedWidth = 256;
    public const double RenderedHeight = 132;

    public FlowDiagramNode(FlowDesignerNode source) : base(source.Name, new Point(source.Position.X, source.Position.Y))
    {
        Source = source;
        Title = source.DisplayName;
        ControlledSize = true;
        Size = new Size(RenderedWidth, RenderedHeight);
        Input = new FlowDiagramPort(this, PortAlignment.Left, FlowDiagramPortDirection.Input);
        Outputs = source.OutputEvents
            .Select(eventName => new FlowDiagramPort(this, eventName == "process" ? PortAlignment.Bottom : PortAlignment.Right, FlowDiagramPortDirection.Output, eventName,
                source.OutputOutcomes.TryGetValue(eventName, out var outcome) ? outcome : null))
            .ToArray();
        AddPort(Input);
        if (source.OutputEvents.Contains("process", StringComparer.Ordinal))
        {
            ProcessingResult = new FlowDiagramPort(this, PortAlignment.Bottom, FlowDiagramPortDirection.Input, "result");
            AddPort(ProcessingResult);
        }
        foreach (var output in Outputs)
            AddPort(output);
    }

    public FlowDesignerNode Source { get; }
    public FlowDiagramPort Input { get; }
    public FlowDiagramPort? ProcessingResult { get; }
    public IReadOnlyList<FlowDiagramPort> Outputs { get; }
}

public enum FlowDiagramPortDirection { Input, Output }

public sealed class FlowDiagramPort(
    FlowDiagramNode parent,
    PortAlignment alignment,
    FlowDiagramPortDirection direction,
    string? eventName = null,
    FlowOutputOutcome? outcome = null) : PortModel(parent, alignment)
{
    public FlowDiagramPortDirection Direction { get; } = direction;
    public string? EventName { get; } = eventName;
    public FlowOutputOutcome? Outcome { get; } = outcome;
    public string? ContractProblem { get; set; }

    public override bool CanAttachTo(Blazor.Diagrams.Core.Models.Base.ILinkable other)
    {
        if (other is not FlowDiagramPort candidate || candidate.Parent == Parent || candidate.Direction == Direction)
            return false;

        if (((FlowDiagramNode)Parent).Locked || ((FlowDiagramNode)candidate.Parent).Locked)
            return false;

        var output = Direction == FlowDiagramPortDirection.Output ? this : candidate;
        var input = Direction == FlowDiagramPortDirection.Input ? this : candidate;
        var outputNode = (FlowDiagramNode)output.Parent;
        var inputNode = (FlowDiagramNode)input.Parent;
        return outputNode.Source.Type != "output" && inputNode.Source.Type != "input";
    }
}

public sealed record FlowDiagramProjection(
    IReadOnlyList<FlowDiagramNode> Nodes,
    IReadOnlyList<LinkModel> Links,
    IReadOnlyDictionary<string, FlowDiagramNode> NodesByName);

public static class FlowDiagramMapper
{
    internal const double ProcessPadding = 88;

    public static FlowDiagramProjection Project(FlowDesignerDocument document)
    {
        var nodes = document.Nodes.Select(node => new FlowDiagramNode(node)).ToArray();
        var byName = nodes.ToDictionary(node => node.Source.Name, StringComparer.Ordinal);
        var links = new List<LinkModel>();
        var hasProcesses = document.Links.Any(link => link.TargetInput == FlowProcessGraph.ProcessResultInput);
        foreach (var link in document.Links.Where(link => byName.ContainsKey(link.From) && byName.ContainsKey(link.To)))
        {
            var output = byName[link.From].Outputs.FirstOrDefault(port => port.EventName == link.Event);
            if (output is null)
                continue;

            var target = byName[link.To];
            var input = link.TargetInput switch
            {
                FlowProcessGraph.ActivationInput => target.Input,
                FlowProcessGraph.ProcessResultInput => target.ProcessingResult,
                _ => null
            };
            if (input is null) continue;
            var model = new LinkModel(link.Id, output, input);
            if (hasProcesses && IsLaneConnection(output, input))
            {
                // Use separate tracks for the forward path, shared failure and outer return.
                model.Router = input == target.ProcessingResult
                    ? new OrthogonalRouter(shapeMargin: 20, globalMargin: 44)
                    : link.Event == "error"
                        ? new OrthogonalRouter(shapeMargin: 16, globalMargin: 24)
                        : new OrthogonalRouter(shapeMargin: 12, globalMargin: 12);
                model.PathGenerator = new StraightPathGenerator(radius: 10);
            }
            model.AddLabel(link.Event, offset: new Point(0, -14));
            links.Add(model);
        }
        return new(nodes, links, byName);
    }

    private static bool IsLaneConnection(FlowDiagramPort output, FlowDiagramPort input)
    {
        var from = output.Parent.Position;
        var to = input.Parent.Position;
        return (output.EventName == "error" && from.X > to.X)
            || (from.X == to.X && Math.Abs(from.Y - to.Y) > FlowDiagramNode.RenderedHeight)
            || (from.Y == to.Y && Math.Abs(from.X - to.X) > FlowDiagramNode.RenderedWidth
                && (output.Alignment == PortAlignment.Bottom || input.Alignment == PortAlignment.Bottom));
    }
}
