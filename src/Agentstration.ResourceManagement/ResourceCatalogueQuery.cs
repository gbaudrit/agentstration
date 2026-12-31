using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement;

public static class ResourceCatalogueQuery
{
    public static async Task<IReadOnlyList<StoredResource<T>>> FilterListedAsync<T>(
        this IResourceLifecycleStore? lifecycle, IReadOnlyList<StoredResource<T>> candidates, CancellationToken cancellationToken) where T : Resource
    {
        if (lifecycle is null || candidates.Count == 0) return candidates;

        var unlisted = await lifecycle.FindUnlistedAsync(candidates.Select(candidate => candidate.Value.Uid).ToArray(), cancellationToken);
        return unlisted.Count == 0 ? candidates : candidates.Where(candidate => !unlisted.Contains(candidate.Value.Uid)).ToArray();
    }

    public static Task<IReadOnlyList<StoredResource<T>>> ListPageAsync<T>(
        this IResourceLifecycleStore? lifecycle,
        Func<int, int, CancellationToken, Task<IReadOnlyList<StoredResource<T>>>> read,
        int skip, int take, CancellationToken cancellationToken) where T : Resource =>
        lifecycle.ListPageAsync(read, skip, take, null, cancellationToken);

    public static async Task<IReadOnlyList<StoredResource<T>>> ListPageAsync<T>(
        this IResourceLifecycleStore? lifecycle,
        Func<int, int, CancellationToken, Task<IReadOnlyList<StoredResource<T>>>> read,
        int skip, int take,
        Func<IReadOnlyList<StoredResource<T>>, CancellationToken, Task<IReadOnlyList<StoredResource<T>>>>? project,
        CancellationToken cancellationToken) where T : Resource
    {
        if (lifecycle is null && project is null) return await read(skip, take, cancellationToken);

        ArgumentOutOfRangeException.ThrowIfNegative(skip);
        ArgumentOutOfRangeException.ThrowIfLessThan(take, 1);
        const int pageSize = 200;
        var entries = new List<StoredResource<T>>();
        for (var offset = 0; entries.Count < take; offset = checked(offset + pageSize))
        {
            var candidates = await read(offset, pageSize, cancellationToken);
            var listed = await lifecycle.FilterListedAsync(candidates, cancellationToken);
            if (project is not null) listed = await project(listed, cancellationToken);
            entries.AddRange(listed.Skip(skip).Take(take - entries.Count));
            skip = Math.Max(0, skip - listed.Count);
            if (candidates.Count < pageSize) break;
        }
        return entries;
    }

    public static async Task<IReadOnlyList<StoredResource<T>>> ProjectListedVersionsAsync<T, TVersion>(
        this IResourceLifecycleStore? lifecycle, IReadOnlyList<StoredResource<T>> candidates,
        string versionKind, Func<T, (string PreferredVersion, IReadOnlyList<TVersion> Versions)> describe,
        Func<TVersion, (string Version, bool Deprecated)> identity,
        Func<T, string, IReadOnlyList<TVersion>, T> project, CancellationToken cancellationToken) where T : Resource
    {
        if (lifecycle is null || candidates.Count == 0) return candidates;

        ResourceLifecycleTarget? Target(T resource, TVersion version) => resource.ScopeRef is { } owner
            ? new(resource.Uid, new(owner, resource.Namespace, versionKind, resource.Name), identity(version).Version)
            : null;

        var catalogues = candidates.Select(stored => (Stored: stored, Catalogue: describe(stored.Value))).ToArray();
        var targets = catalogues.SelectMany(candidate => candidate.Catalogue.Versions.Select(version => Target(candidate.Stored.Value, version)))
            .OfType<ResourceLifecycleTarget>().Distinct().ToArray();
        var unlisted = targets.Length == 0 ? null : await lifecycle.FindUnlistedTargetsAsync(targets, cancellationToken);
        if (unlisted?.Count is null or 0 && catalogues.All(candidate => candidate.Catalogue.Versions.Count > 0)) return candidates;

        var rows = new List<StoredResource<T>>(candidates.Count);
        foreach (var (stored, catalogue) in catalogues)
        {
            var listed = catalogue.Versions.Where(version => Target(stored.Value, version) is not { } target || unlisted?.Contains(target) != true).ToArray();
            if (listed.Length == 0) continue;
            if (listed.Length == catalogue.Versions.Count)
            {
                rows.Add(stored);
                continue;
            }

            var choices = listed.Select(identity).ToArray();
            var preferred = choices.Any(choice => choice.Version == catalogue.PreferredVersion) ? catalogue.PreferredVersion
                : choices.FirstOrDefault(choice => !choice.Deprecated).Version ?? choices[0].Version;
            rows.Add(stored with { Value = project(stored.Value, preferred, listed) });
        }
        return rows;
    }
}
