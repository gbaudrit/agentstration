using System.Text.Json;

namespace Agentstration.Flows.Application;

public sealed record FlowCollectionSourceContext(
    FlowRun Run, string StepName, FlowCollectionSource Binding, JsonElement Arguments);

/// <summary>Identifies the admitted collection and provider material needed to reopen it.</summary>
public sealed record FlowCollectionSourceLease(string Identity, JsonElement? State, DateTimeOffset ExpiresAt);

public sealed record FlowCollectionSourcePage(JsonElement Value, string? NextPosition);

/// <summary>Provider-specific resolution and authorization for an authority-owned traversal.</summary>
public interface IFlowCollectionSourceReader
{
    string Kind { get; }

    bool SupportsDurableContinuation(FlowCollectionSource binding);

    /// <summary>Resolve the exact collection and return bounded durable provider state.</summary>
    Task<FlowCollectionSourceLease> AdmitAsync(FlowCollectionSourceContext context, CancellationToken cancellationToken);

    /// <summary>Check live access when reading a page, including replay of an admitted page.</summary>
    Task AuthorizeAsync(FlowCollectionSourceContext context, FlowCollectionSourceLease lease, CancellationToken cancellationToken);

    /// <summary>Read the given position in the admitted collection. A null position selects its first page.</summary>
    Task<FlowCollectionSourcePage> ReadAsync(FlowCollectionSourceContext context, FlowCollectionSourceLease lease,
        string? position, CancellationToken cancellationToken);
}
