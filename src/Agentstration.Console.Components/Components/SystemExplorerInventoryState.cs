namespace Agentstration.Web.Components;

public sealed record SystemExplorerInventoryState
{
    public bool Links { get; init; }
    public CollectionQuery Resources { get; init; } = new();
    public CollectionQuery Relations { get; init; } = new();
}
