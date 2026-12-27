using System.Globalization;
using Agentstration.Flows;
using Agentstration.Web.FlowDesigner.Diagramming;
using Blazor.Diagrams.Core.Anchors;
using Blazor.Diagrams.Core.Behaviors;
using Blazor.Diagrams.Core.Events;
using Blazor.Diagrams.Core.Models.Base;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.FlowDesigner.Components;

public partial class FlowCanvas
{
    [Parameter] public Func<string, string, string, string?>? TargetInputProblem { get; set; }
    private sealed record PortChoices(
        string Position, bool ChooseOutput, string? ExistingLink, IReadOnlyList<FlowTransitionDefinition> Transitions);

    private PortChoices? portChoices;
    private ElementReference portChoiceGroup;
    private bool focusPortChoices;
    private string? dropProblem;
    private string? restoreDroppedLink;

    private void CompleteDrop(Model? model, PointerEventArgs args)
    {
        if (IsReadOnly || diagram.Container is not { } container
            || diagram.GetBehavior<DragNewLinkBehavior>()?.OngoingLink is not { } link
            || link.Source.Model is not FlowDiagramPort fixedPort)
            return;

        var existingId = Document.Links.Any(saved => saved.Id == link.Id) ? link.Id : null;
        var point = diagram.GetRelativeMousePoint(args.ClientX, args.ClientY);
        var nodes = diagram.Nodes.OfType<FlowDiagramNode>();
        var port = model as FlowDiagramPort;
        // Touch pointers may report their capture target. Coordinates identify the handle under the release point.
        if (model is not FlowDiagramNode && (port is null || port == fixedPort))
            port = nodes.SelectMany(node => node.Ports).OfType<FlowDiagramPort>()
                .FirstOrDefault(candidate => candidate != fixedPort && candidate.Initialized && candidate.Visible
                    && candidate.GetBounds().ContainsPoint(point));
        if (port is not null)
        {
            var problem = fixedPort.CanAttachTo(port) ? Problem(fixedPort, port) : Localizer["ConnectionTargetUnavailable"].Value;
            if (problem is null)
                link.SetTarget(new SinglePortAnchor(port));
            else
                RejectDrop(link, existingId, problem);
            return;
        }

        var target = model as FlowDiagramNode ?? nodes.LastOrDefault(node => node.GetBounds()?.ContainsPoint(point) == true);
        if (target is null) return;
        var options = target.Ports.OfType<FlowDiagramPort>()
            .Where(port => fixedPort.CanAttachTo(port) && Problem(fixedPort, port) is null).ToArray();
        if (options.Length == 1)
        {
            link.SetTarget(new SinglePortAnchor(options[0]));
            return;
        }
        if (options.Length == 0)
        {
            var problem = target.Ports.OfType<FlowDiagramPort>().Where(port => fixedPort.CanAttachTo(port))
                .Select(port => Problem(fixedPort, port)).OfType<string>().FirstOrDefault()
                ?? Localizer["ConnectionTargetUnavailable"].Value;
            RejectDrop(link, existingId, problem);
            return;
        }

        var local = diagram.GetRelativePoint(args.ClientX, args.ClientY);
        var x = Math.Clamp(local.X, 8, Math.Max(8, container.Width - 184));
        var y = Math.Clamp(local.Y, 8, Math.Max(8, container.Height - 144));
        var position = string.Create(CultureInfo.InvariantCulture, $"left:{x:F0}px;top:{y:F0}px");
        portChoices = new(position, fixedPort.Direction == FlowDiagramPortDirection.Input,
            existingId, options.Select(port => MakeTransition(fixedPort, port, existingId)).ToArray());
        restoreDroppedLink = existingId;
        focusPortChoices = true;
        _ = InvokeAsync(StateHasChanged);
    }

    private void RejectDrop(BaseLinkModel link, string? existingId, string problem)
    {
        restoreDroppedLink = existingId;
        ReportDropProblem(problem);
        // Removing the temporary link also detaches its commit callbacks.
        diagram.Links.Remove(link);
    }

    private static FlowTransitionDefinition? LinkTransition(BaseLinkModel link, string? id = null) =>
        link.Source.Model is FlowDiagramPort first && link.Target.Model is FlowDiagramPort second && first.CanAttachTo(second)
            ? MakeTransition(first, second, id)
            : null;

    private static FlowTransitionDefinition MakeTransition(FlowDiagramPort first, FlowDiagramPort second, string? id)
    {
        var output = first.Direction == FlowDiagramPortDirection.Output ? first : second;
        var input = first.Direction == FlowDiagramPortDirection.Input ? first : second;
        var from = ((FlowDiagramNode)output.Parent).Source.Name;
        var to = ((FlowDiagramNode)input.Parent).Source.Name;
        var eventName = output.EventName!;
        return new(id ?? $"{from}-{eventName}-{to}", from, eventName, to)
        {
            TargetInput = input.EventName ?? FlowProcessGraph.ActivationInput
        };
    }

    private async Task ChoosePortAsync(PortChoices choices, FlowTransitionDefinition transition)
    {
        DismissPortChoices();
        if (choices.ExistingLink is null)
            await TransitionCreated.InvokeAsync(transition);
        else
            await TransitionReconnected.InvokeAsync(new(transition.Id, transition.FromStep, transition.ToStep, transition.Event, transition.TargetInput));
    }

    private void DismissPortChoicesOnEscape(Microsoft.AspNetCore.Components.Web.KeyboardEventArgs args)
    {
        if (args.Key == "Escape") DismissPortChoices();
    }

    private void DismissPortChoices()
    {
        portChoices = null;
        focusPortChoices = false;
    }

    private void ClearDrop(Model? model, PointerEventArgs args)
    {
        if (dropProblem is null && portChoices is null) return;
        dropProblem = null;
        DismissPortChoices();
        _ = InvokeAsync(StateHasChanged);
    }

    public void ReportDropProblem(string problem)
    {
        dropProblem = problem;
        _ = InvokeAsync(StateHasChanged);
    }

    private string InputPortName(string? port) =>
        Localizer[port == FlowProcessGraph.ProcessResultInput ? "ConnectionResultInput" : "ConnectionActivationInput"];

    private async Task RestoreConnectionsAsync()
    {
        await Task.Yield();
        if (disposed) return;
        Rebuild();
        await InvokeAsync(StateHasChanged);
    }
}
