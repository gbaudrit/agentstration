using Agentstration.Bootstrap.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Components.Bootstrap;

/// <summary>One read-only preview and the exact selection that produced it.</summary>
public sealed record BootstrapResourceSelectionPreview(BootstrapProfileSelection Selection, BootstrapCompositionPreview Preview);

internal enum BootstrapResourceSelectionState { Available, Explicit, Required, Installed }

internal sealed record BootstrapResourceSelectionRow(ResourceAddress Resource, ResourceScopeRef Scope,
    BootstrapCatalogUnitPin? Pin, BootstrapResourceSelectionState State, bool Satisfied, bool Selectable,
    IReadOnlyList<BootstrapCompositionDependencyEdge> Reasons, IReadOnlyList<string> Profiles);

internal static class BootstrapResourceSelectorModel
{
    internal static IReadOnlyList<BootstrapResourceSelectionRow> Rows(IReadOnlyList<BootstrapCatalogUnitPin> catalogue,
        IReadOnlyList<BootstrapCatalogUnitPin> selected, ResourceScopeRef target, BootstrapCompositionPreview? preview)
    {
        var composition = preview?.Composition;
        var dependencies = composition?.Dependencies;
        var actions = (preview?.DeclarativePlan?.Actions ?? []).Where(action => action.Resource is not null && action.Owner is not null)
            .ToLookup(action => Address(action.Owner!.Value, action.Resource!.Value));
        var incoming = (dependencies?.Edges ?? []).Where(edge => edge.TargetAddress is not null)
            .ToLookup(edge => edge.TargetAddress!.Value);
        var supplied = (composition?.Roots ?? []).Concat(dependencies?.Discovered ?? []).ToArray();
        var suppliedByPin = supplied.Where(root => root.Catalog is not null).ToLookup(root => root.Catalog!);
        var selectable = catalogue.ToHashSet();
        var explicitRoots = selected.ToHashSet();
        var rows = new List<BootstrapResourceSelectionRow>();

        foreach (var pin in catalogue.Concat(selected).Concat(suppliedByPin.Select(group => group.Key)).Distinct())
        {
            var manifest = pin.Reference.Manifest;
            var publication = suppliedByPin[pin].FirstOrDefault();
            var address = publication?.Target ?? new ScopedResourceAddress(target, manifest.Namespace, manifest.Kind, manifest.Name);
            var action = publication is null ? null : actions[address].FirstOrDefault();
            var state = explicitRoots.Contains(pin) ? BootstrapResourceSelectionState.Explicit
                : publication is null ? BootstrapResourceSelectionState.Available : BootstrapResourceSelectionState.Required;
            rows.Add(new(address.Address, address.ScopeRef, pin, state, action?.Kind == BootstrapDeclarativeActionKind.Retain,
                selectable.Contains(pin) || explicitRoots.Contains(pin), publication is null ? [] : incoming[address].ToArray(), Profiles(action)));
        }

        foreach (var root in supplied.Where(root => root.Catalog is null))
        {
            var action = actions[root.Target].FirstOrDefault();
            rows.Add(new(root.Target.Address, root.Target.ScopeRef, null, BootstrapResourceSelectionState.Required,
                action?.Kind == BootstrapDeclarativeActionKind.Retain, false, incoming[root.Target].ToArray(), Profiles(action)));
        }

        var planned = supplied.Select(root => root.Target).ToHashSet();
        foreach (var group in actions.Where(group => !planned.Contains(group.Key) && incoming[group.Key].Any(edge => edge.State == "Persisted")))
        {
            if (group.All(action => action.Kind != BootstrapDeclarativeActionKind.Retain)) continue;
            rows.Add(new(group.Key.Address, group.Key.ScopeRef, null, BootstrapResourceSelectionState.Installed, true, false,
                incoming[group.Key].Where(edge => edge.State == "Persisted").ToArray(), []));
        }

        return rows.OrderBy(row => row.State == BootstrapResourceSelectionState.Available)
            .ThenBy(row => row.Resource.Kind, StringComparer.Ordinal).ThenBy(row => row.Resource.Namespace.Value, StringComparer.Ordinal)
            .ThenBy(row => row.Resource.Name, StringComparer.Ordinal).ThenBy(row => row.Pin?.Reference.Manifest.Version, StringComparer.Ordinal).ToArray();
    }

    private static IReadOnlyList<string> Profiles(BootstrapDeclarativePlanAction? action) => action?.Reasons
        .Where(reason => reason.StartsWith("profile:", StringComparison.Ordinal)).Select(reason => reason["profile:".Length..]).Distinct().ToArray() ?? [];

    private static ScopedResourceAddress Address(ResourceScopeRef owner, ResourceAddress address) =>
        new(owner, address.Namespace, address.Kind, address.Name);
}
