using Agentstration.SystemGraph.Contracts;
using Microsoft.AspNetCore.Components;

namespace Agentstration.Web.Components.ResourceRelations;

/// <summary>A selected node and its metadata fallback, rendered by the embedding host.</summary>
public sealed record ResourceRelationsSelection(SystemGraphNode Node, RenderFragment Metadata,
    IReadOnlyList<SystemGraphNode> RepresentedNodes);
