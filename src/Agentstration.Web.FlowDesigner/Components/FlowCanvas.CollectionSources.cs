using Agentstration.Flows;
using Agentstration.Resources;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Agentstration.Web.FlowDesigner.Components;

public sealed record CollectionSourceDrop(string Step, ResourceReference? Resource, string? Unit);

public partial class FlowCanvas
{
    [Parameter] public ResourceScopeRef? CollectionOwner { get; set; }
    [Parameter] public ResourceNamespace CollectionNamespace { get; set; } = ResourceNamespace.Default;
    [Parameter] public IReadOnlyList<FlowCollectionSourceChoice> CollectionChoices { get; set; } = [];
    [Parameter] public EventCallback<CollectionSourceDrop> CollectionBindingRequested { get; set; }

    // A Bootstrap reference may omit either coordinate. Resolve it for display and drops
    // without changing the authored graph or its publication hash.
    private ResourceReference ResolveCollectionResource(ResourceReference resource) => resource with
    {
        ScopeRef = resource.ScopeRef ?? CollectionOwner,
        Namespace = resource.Namespace ?? CollectionNamespace
    };

    private string CollectionResourceLabel(ResourceReference resource) =>
        FlowInspectorPresentation.CollectionResourceLabel(Localizer, resource, CollectionOwner, CollectionNamespace);

    private IReadOnlyList<ResourceReference> CollectionResources => CollectionChoices.Where(choice => choice.Active)
        .Select(choice => choice.Resource).Concat(Document.Nodes.Select(node => node.CollectionSource?.Resource).OfType<ResourceReference>())
        .Select(ResolveCollectionResource).Distinct().ToArray();

    private IEnumerable<string> ConnectedUnits(ResourceReference resource) => Document.Nodes
        .Select(node => node.CollectionSource).OfType<FlowCollectionSource>().Where(source => resource == ResolveCollectionResource(source.Resource))
        .Select(source => source.Output).Distinct(StringComparer.Ordinal);

    [JSInvokable]
    public Task CompleteCollectionBinding(string step, int? resourceIndex, string? unit)
    {
        if (IsReadOnly || !Document.Nodes.Any(node => node.Name == step && node.Type == "foreach")) return Task.CompletedTask;
        var resources = CollectionResources;
        if (resourceIndex is { } index && (index < 0 || index >= resources.Count
            || unit is not null && !ConnectedUnits(resources[index]).Contains(unit, StringComparer.Ordinal)))
            return Task.CompletedTask;
        return CollectionBindingRequested.InvokeAsync(new(step, resourceIndex is { } selected ? resources[selected] : null, unit));
    }
}
