using Agentstration.Agents;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Web.Components.Pages;

internal sealed record AgentToolAccess(ResourceReference Reference, ToolResource? Tool,
    ResourceReference? Direct, IReadOnlyList<ToolSetVersionResource> Sources)
{
    public string Name => Tool?.Definition.ExternalId ?? Reference.Name;
    public bool Available => Tool?.Definition is { Enabled: true, Discovery.Available: true };

    public static ResourceReference Identity(ToolResource tool) => new(tool.Name, tool.ScopeRef, tool.Namespace);

    public static string MemberId(PublishedToolSetMember member) =>
        ToolResourceIdentity.CatalogId(member.ToolNamespace, member.ToolName);

    public static ToolSetVersionResource? Resolve(AgentToolSetSelection selection,
        IReadOnlyList<ToolSetVersionResource> versions, string ownerNamespace) =>
        versions.Where(v => v.ToolSetName == selection.ToolSet.Name && v.Version == selection.Version
            && string.Equals(v.Namespace.Value, selection.ToolSet.Namespace?.Value ?? ownerNamespace, StringComparison.OrdinalIgnoreCase)
            && (selection.ToolSet.ScopeRef is null || v.ScopeRef == selection.ToolSet.ScopeRef))
            .OrderByDescending(v => v.ScopeRef?.Kind).FirstOrDefault();

    public static IReadOnlyList<ToolSetVersionResource> IncludeRetained(
        IReadOnlyList<ToolSetVersionResource> listed, IReadOnlyList<ToolSetVersionResource> retained,
        IReadOnlyList<AgentToolSetSelection> selections, string ownerNamespace)
    {
        if (retained.Count == 0) return listed;
        var candidates = listed.Concat(retained).ToArray();
        var assigned = selections.Select(selection => Resolve(selection, candidates, ownerNamespace)).OfType<ToolSetVersionResource>();
        return listed.Concat(assigned).DistinctBy(version => (version.ScopeRef, version.Namespace, version.ToolSetName, version.Version)).ToArray();
    }

    public static Dictionary<ResourceReference, AgentToolAccess> Create(
        IReadOnlyList<ToolResource> tools, IReadOnlyList<ResourceReference> direct,
        IReadOnlyList<ToolSetVersionResource> versions, IReadOnlyList<AgentToolSetSelection> selections, string ownerNamespace)
    {
        var catalog = tools.DistinctBy(Identity).ToDictionary(Identity);
        var rows = new Dictionary<ResourceReference, AgentToolAccess>();
        foreach (var reference in direct)
        {
            var tool = tools.Where(t => t.Name == reference.Name
                    && string.Equals(t.Namespace.Value, reference.Namespace?.Value ?? ownerNamespace, StringComparison.OrdinalIgnoreCase)
                    && (reference.ScopeRef is null || t.ScopeRef == reference.ScopeRef))
                .OrderByDescending(t => t.ScopeRef?.Kind).FirstOrDefault();
            var id = tool is null ? reference : Identity(tool);
            rows[id] = new(id, tool, reference, []);
        }
        foreach (var selection in selections)
        {
            var version = Resolve(selection, versions, ownerNamespace);
            if (version is null) continue;
            foreach (var member in version.Members)
            {
                if (selection.Members.Count > 0 && !selection.Members.Contains(MemberId(member), StringComparer.Ordinal)) continue;
                var id = new ResourceReference(member.ToolName, member.ToolScopeRef, member.ToolNamespace);
                var row = rows.GetValueOrDefault(id) ?? new AgentToolAccess(id, catalog.GetValueOrDefault(id), null, []);
                rows[id] = row with { Sources = [.. row.Sources, version] };
            }
        }
        return rows;
    }
}
