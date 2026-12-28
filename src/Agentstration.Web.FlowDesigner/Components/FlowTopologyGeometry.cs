using System.Globalization;

namespace Agentstration.Web.FlowDesigner.Components;

internal sealed record FlowTopologyGeometry(
    IReadOnlyList<FlowTopologyPositionedNode> Nodes,
    IReadOnlyList<FlowTopologyPositionedEdge> Edges,
    double CanvasWidth,
    double CanvasHeight)
{
    public const double NodeWidth = 172;
    public const double NodeHeight = 76;

    private const double OuterPadding = 72;
    private const double PortGap = 14;
    private const double BypassLaneGap = 16;
    private const double BypassLaneDistance = 52;
    private const double ReturnControlX = 156;
    private const double ReturnControlY = 96;
    private const double TransferBadgeOffset = 18;
    private const double TransferBadgeProgress = 0.72;

    public static FlowTopologyGeometry Calculate(FlowTopologyGraph graph)
    {
        if (graph.Nodes.Count == 0) return new([], [], 600, 260);

        var sourceNodes = graph.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var validEdges = graph.Edges
            .Where(edge => sourceNodes.ContainsKey(edge.From) && sourceNodes.ContainsKey(edge.To))
            .ToArray();
        var minimumX = graph.Nodes.Min(node => node.X);
        var minimumY = graph.Nodes.Min(node => node.Y);
        var owners = validEdges.Where(edge => edge.IsProcessReturn).Select(edge => sourceNodes[edge.To]).ToArray();
        // Leave space for an outer arc even when a process is the first or last step.
        var horizontal = graph.Layout == "horizontal";
        var paddingX = horizontal && owners.Any(node => node.X == minimumX) ? ReturnControlX + OuterPadding : OuterPadding;
        var paddingY = !horizontal && owners.Any(node => node.Y == minimumY) ? ReturnControlY + OuterPadding : OuterPadding;
        var nodes = graph.Nodes
            .Select(node => new FlowTopologyPositionedNode(node, node.X - minimumX + paddingX, node.Y - minimumY + paddingY))
            .ToArray();
        var byId = nodes.ToDictionary(node => node.Node.Id, StringComparer.Ordinal);
        var bypasses = validEdges
            .ToDictionary(edge => edge.Id, edge => Bypass(edge, byId, owners), StringComparer.Ordinal);
        var endpointSides = validEdges
            .Select(edge => Sides(edge, byId[edge.From], byId[edge.To], bypasses[edge.Id]))
            .ToDictionary(item => item.Edge.Id, StringComparer.Ordinal);
        var portOffsets = PortOffsets(validEdges, byId, endpointSides);
        var routedEdges = validEdges.Select(edge =>
        {
            var sides = endpointSides[edge.Id];
            var start = Anchor(byId[edge.From], sides.Start, portOffsets[new EdgeEndpoint(edge.Id, true)]);
            var end = Anchor(byId[edge.To], sides.End, portOffsets[new EdgeEndpoint(edge.Id, false)]);
            var hasReverse = validEdges.Any(candidate => candidate.From == edge.To && candidate.To == edge.From);
            return Route(edge, start, end, sides.Start, sides.End, hasReverse, bypasses[edge.Id]);
        }).ToArray();

        var canvasWidth = Math.Max(600, nodes.Max(node => node.X) + NodeWidth + OuterPadding);
        var canvasHeight = Math.Max(240, nodes.Max(node => node.Y) + NodeHeight + OuterPadding);
        foreach (var edge in routedEdges.Where(edge => edge.Edge.IsProcessReturn))
        {
            canvasWidth = Math.Max(canvasWidth, edge.LabelX + edge.LabelWidth / 2 + 12);
            canvasHeight = Math.Max(canvasHeight, edge.LabelY + 24);
        }
        var edges = routedEdges.Select(edge => IsTransferBadge(edge.Edge)
            ? edge with
            {
                LabelX = Math.Clamp(edge.LabelX, (edge.LabelWidth / 2) + 8, canvasWidth - (edge.LabelWidth / 2) - 8),
                LabelY = Math.Clamp(edge.LabelY, 14, canvasHeight - 14)
            }
            : edge).ToArray();
        return new(nodes, edges, canvasWidth, canvasHeight);
    }

    private static BypassDirection Bypass(
        FlowTopologyEdge edge,
        IReadOnlyDictionary<string, FlowTopologyPositionedNode> nodes,
        FlowTopologyNode[] owners)
    {
        var from = nodes[edge.From];
        var to = nodes[edge.To];
        var fromX = CenterX(from);
        var fromY = CenterY(from);
        var toX = CenterX(to);
        var toY = CenterY(to);
        // Route process returns outside the body, away from the shared failure exit.
        if (edge.IsProcessReturn && fromX == toX && fromY > toY)
        {
            return from.Node.X <= owners.Average(node => node.X) ? BypassDirection.Left : BypassDirection.Right;
        }
        if (edge.IsProcessReturn && fromY == toY && fromX > toX)
        {
            return from.Node.Y <= owners.Average(node => node.Y) ? BypassDirection.Above : BypassDirection.Below;
        }
        var horizontal = Math.Abs(toX - fromX) >= Math.Abs(toY - fromY);
        var obstructed = nodes.Values.Any(node =>
        {
            if (node.Node.Id == edge.From || node.Node.Id == edge.To) return false;
            var nodeX = CenterX(node);
            var nodeY = CenterY(node);
            if (horizontal)
            {
                if (nodeX <= Math.Min(fromX, toX) || nodeX >= Math.Max(fromX, toX)) return false;
                var progress = (nodeX - fromX) / (toX - fromX);
                var pathY = fromY + ((toY - fromY) * progress);
                return Math.Abs(nodeY - pathY) < NodeHeight;
            }

            if (nodeY <= Math.Min(fromY, toY) || nodeY >= Math.Max(fromY, toY)) return false;
            var verticalProgress = (nodeY - fromY) / (toY - fromY);
            var pathX = fromX + ((toX - fromX) * verticalProgress);
            return Math.Abs(nodeX - pathX) < NodeWidth;
        });
        if (!obstructed) return BypassDirection.None;
        return horizontal ? BypassDirection.Below : BypassDirection.Right;
    }

    private static EdgeSides Sides(
        FlowTopologyEdge edge,
        FlowTopologyPositionedNode from,
        FlowTopologyPositionedNode to,
        BypassDirection bypass)
    {
        if (edge.From == edge.To) return new(edge, PortSide.Right, PortSide.Top);
        if (bypass == BypassDirection.Left) return new(edge, PortSide.Left, PortSide.Left);
        if (bypass == BypassDirection.Above) return new(edge, PortSide.Top, PortSide.Top);
        if (bypass == BypassDirection.Right) return new(edge, PortSide.Right, PortSide.Right);
        if (bypass == BypassDirection.Below) return new(edge, PortSide.Bottom, PortSide.Bottom);

        var differenceX = CenterX(to) - CenterX(from);
        var differenceY = CenterY(to) - CenterY(from);
        if (Math.Abs(differenceX) >= Math.Abs(differenceY))
        {
            return differenceX >= 0
                ? new(edge, PortSide.Right, PortSide.Left)
                : new(edge, PortSide.Left, PortSide.Right);
        }

        return differenceY >= 0
            ? new(edge, PortSide.Bottom, PortSide.Top)
            : new(edge, PortSide.Top, PortSide.Bottom);
    }

    private static IReadOnlyDictionary<EdgeEndpoint, double> PortOffsets(
        IReadOnlyList<FlowTopologyEdge> edges,
        IReadOnlyDictionary<string, FlowTopologyPositionedNode> nodes,
        IReadOnlyDictionary<string, EdgeSides> sides)
    {
        var endpoints = edges.SelectMany(edge => new[]
        {
            Endpoint(edge, true, edge.From, edge.To, sides[edge.Id].Start, nodes),
            Endpoint(edge, false, edge.To, edge.From, sides[edge.Id].End, nodes)
        });
        var offsets = new Dictionary<EdgeEndpoint, double>();
        foreach (var group in endpoints.GroupBy(endpoint => (endpoint.NodeId, endpoint.Side)))
        {
            var ordered = group
                .OrderBy(endpoint => endpoint.CounterpartCoordinate)
                .ThenBy(endpoint => endpoint.Key.EdgeId, StringComparer.Ordinal)
                .ThenBy(endpoint => endpoint.Key.IsStart)
                .ToArray();
            var availableSpan = group.Key.Side is PortSide.Left or PortSide.Right ? NodeHeight - 28 : NodeWidth - 40;
            var span = Math.Min(availableSpan, Math.Max(0, ordered.Length - 1) * PortGap);
            for (var index = 0; index < ordered.Length; index++)
            {
                offsets[ordered[index].Key] = ordered.Length == 1 ? 0 : (-span / 2) + (span * index / (ordered.Length - 1));
            }
        }

        return offsets;
    }

    private static PortEndpoint Endpoint(
        FlowTopologyEdge edge,
        bool isStart,
        string nodeId,
        string counterpartId,
        PortSide side,
        IReadOnlyDictionary<string, FlowTopologyPositionedNode> nodes)
    {
        var counterpart = nodes[counterpartId];
        var coordinate = side is PortSide.Left or PortSide.Right ? CenterY(counterpart) : CenterX(counterpart);
        return new(new(edge.Id, isStart), nodeId, side, coordinate);
    }

    private static FlowTopologyPoint Anchor(FlowTopologyPositionedNode node, PortSide side, double offset) => side switch
    {
        PortSide.Left => new(node.X, CenterY(node) + offset),
        PortSide.Right => new(node.X + NodeWidth, CenterY(node) + offset),
        PortSide.Top => new(CenterX(node) + offset, node.Y),
        PortSide.Bottom => new(CenterX(node) + offset, node.Y + NodeHeight),
        _ => throw new ArgumentOutOfRangeException(nameof(side))
    };

    private static FlowTopologyPositionedEdge Route(
        FlowTopologyEdge edge,
        FlowTopologyPoint start,
        FlowTopologyPoint end,
        PortSide startSide,
        PortSide endSide,
        bool hasReverse,
        BypassDirection bypass)
    {
        if (edge.From == edge.To)
        {
            var loopX = start.X + 54;
            var loopY = end.Y - 42;
            return new(edge,
                Svg($"M {start.X} {start.Y} C {loopX} {start.Y}, {loopX} {loopY}, {end.X} {loopY} C {end.X - 32} {loopY}, {end.X - 32} {end.Y}, {end.X} {end.Y}"),
                loopX, IsTransferBadge(edge) ? loopY : loopY - 12, LabelWidth(edge));
        }

        if (start == end) return new(edge, Svg($"M {start.X} {start.Y}"), start.X, start.Y, LabelWidth(edge));

        var laneOffset = hasReverse && string.CompareOrdinal(edge.From, edge.To) > 0 ? BypassLaneGap : 0;
        if (bypass is BypassDirection.Right or BypassDirection.Left)
        {
            var distance = edge.IsProcessReturn ? ReturnControlX : BypassLaneDistance + laneOffset;
            var laneX = bypass == BypassDirection.Left ? Math.Min(start.X, end.X) - distance : Math.Max(start.X, end.X) + distance;
            return Positioned(edge, start, new(laneX, start.Y), new(laneX, end.Y), end);
        }

        if (bypass is BypassDirection.Below or BypassDirection.Above)
        {
            var distance = edge.IsProcessReturn ? ReturnControlY : BypassLaneDistance + laneOffset;
            var laneY = bypass == BypassDirection.Above ? Math.Min(start.Y, end.Y) - distance : Math.Max(start.Y, end.Y) + distance;
            return Positioned(edge, start, new(start.X, laneY), new(end.X, laneY), end);
        }

        var horizontal = startSide is PortSide.Left or PortSide.Right && endSide is PortSide.Left or PortSide.Right;
        var controlX = horizontal ? (start.X + end.X) / 2 : start.X;
        var controlY = horizontal ? start.Y : (start.Y + end.Y) / 2;
        var secondControlX = horizontal ? controlX : end.X;
        var secondControlY = horizontal ? end.Y : controlY;
        return Positioned(edge, start, new(controlX, controlY), new(secondControlX, secondControlY), end);
    }

    private static FlowTopologyPositionedEdge Positioned(
        FlowTopologyEdge edge,
        FlowTopologyPoint start,
        FlowTopologyPoint firstControl,
        FlowTopologyPoint secondControl,
        FlowTopologyPoint end)
    {
        var path = Svg($"M {start.X} {start.Y} C {firstControl.X} {firstControl.Y}, {secondControl.X} {secondControl.Y}, {end.X} {end.Y}");
        if (!IsTransferBadge(edge))
        {
            var middle = CubicPoint(start, firstControl, secondControl, end, .5);
            return new(edge, path, middle.X, middle.Y - (edge.IsProcessReturn ? 0 : 12), LabelWidth(edge));
        }

        var point = CubicPoint(start, firstControl, secondControl, end, TransferBadgeProgress);
        var tangent = CubicTangent(start, firstControl, secondControl, end, TransferBadgeProgress);
        var length = Math.Sqrt((tangent.X * tangent.X) + (tangent.Y * tangent.Y));
        var offsetX = length == 0 ? 0 : (tangent.Y / length) * TransferBadgeOffset;
        var offsetY = length == 0 ? -TransferBadgeOffset : (-tangent.X / length) * TransferBadgeOffset;
        return new(edge, path, point.X + offsetX, point.Y + offsetY, LabelWidth(edge));
    }

    private static FlowTopologyPoint CubicPoint(
        FlowTopologyPoint start,
        FlowTopologyPoint firstControl,
        FlowTopologyPoint secondControl,
        FlowTopologyPoint end,
        double progress)
    {
        var remaining = 1 - progress;
        return new(
            (remaining * remaining * remaining * start.X)
                + (3 * remaining * remaining * progress * firstControl.X)
                + (3 * remaining * progress * progress * secondControl.X)
                + (progress * progress * progress * end.X),
            (remaining * remaining * remaining * start.Y)
                + (3 * remaining * remaining * progress * firstControl.Y)
                + (3 * remaining * progress * progress * secondControl.Y)
                + (progress * progress * progress * end.Y));
    }

    private static FlowTopologyPoint CubicTangent(
        FlowTopologyPoint start,
        FlowTopologyPoint firstControl,
        FlowTopologyPoint secondControl,
        FlowTopologyPoint end,
        double progress)
    {
        var remaining = 1 - progress;
        return new(
            (3 * remaining * remaining * (firstControl.X - start.X))
                + (6 * remaining * progress * (secondControl.X - firstControl.X))
                + (3 * progress * progress * (end.X - secondControl.X)),
            (3 * remaining * remaining * (firstControl.Y - start.Y))
                + (6 * remaining * progress * (secondControl.Y - firstControl.Y))
                + (3 * progress * progress * (end.Y - secondControl.Y)));
    }

    private static double LabelWidth(FlowTopologyEdge edge)
    {
        if (edge.Label is null) return 0;
        return IsTransferBadge(edge)
            ? Math.Clamp(18 + (TransferBadgeText(edge.Label).Length * 6), 30, 88)
            : Math.Clamp(30 + (edge.Label.Length * 5.5), 84, 184);
    }

    private static bool IsTransferBadge(FlowTopologyEdge edge) =>
        edge.State == FlowTopologyEdgeState.Observed
        && edge.Label?.StartsWith("handoff · ", StringComparison.Ordinal) == true;

    private static string TransferBadgeText(string label) => label["handoff · ".Length..].Replace(", ", " · ", StringComparison.Ordinal);

    private static double CenterX(FlowTopologyPositionedNode node) => node.X + (NodeWidth / 2);

    private static double CenterY(FlowTopologyPositionedNode node) => node.Y + (NodeHeight / 2);

    private static string Svg(FormattableString value) => value.ToString(CultureInfo.InvariantCulture);

    private enum PortSide
    {
        Left,
        Right,
        Top,
        Bottom
    }

    private enum BypassDirection
    {
        None,
        Left,
        Above,
        Right,
        Below
    }

    private readonly record struct EdgeEndpoint(string EdgeId, bool IsStart);
    private sealed record PortEndpoint(EdgeEndpoint Key, string NodeId, PortSide Side, double CounterpartCoordinate);
    private sealed record EdgeSides(FlowTopologyEdge Edge, PortSide Start, PortSide End);
}

internal sealed record FlowTopologyPositionedNode(FlowTopologyNode Node, double X, double Y);
internal sealed record FlowTopologyPositionedEdge(FlowTopologyEdge Edge, string Path, double LabelX, double LabelY, double LabelWidth);
internal readonly record struct FlowTopologyPoint(double X, double Y);
