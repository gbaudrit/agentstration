using System.Net;
using Agentstration.Api.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;

namespace Agentstration.Web.Components;

/// <summary>Load only the information resources requested by this Pack, using the active Console's authorized lists.</summary>
public sealed class PackInformationTargets(
    IStoragesClient storages, IDataSourcesClient sources, IStoresClient stores, KnowledgeDefinitionsApiClient knowledge)
{
    internal static bool Supports(PackBindingTargetKind kind) => kind is PackBindingTargetKind.Storage
        or PackBindingTargetKind.StoreProfile or PackBindingTargetKind.KnowledgeBinding or PackBindingTargetKind.DataSource;

    internal async Task<PackTargetOptions> LoadAsync(PackInstallationPreview preview, ConsoleContextSnapshot? context, CancellationToken ct)
    {
        if (context is null || !ResourceScopeRef.TryParse(context.SelectedScopeRef, out var current))
            return new();
        var target = preview.TargetScope switch
        {
            ResourceScopeKind.Instance => ResourceScopeRef.Instance,
            ResourceScopeKind.Tenant when current.Kind != ResourceScopeKind.Instance && context.TenantId != Guid.Empty =>
                ResourceScopeRef.Tenant(context.TenantId),
            ResourceScopeKind.Workspace when current.Kind == ResourceScopeKind.Workspace => current,
            _ => default
        };
        if (target == default) return new();

        var options = new PackTargetOptions();
        foreach (var kind in preview.Bindings.Select(binding => binding.TargetKind).Where(Supports).Distinct())
        {
            try
            {
                options[kind] = kind switch
                {
                    PackBindingTargetKind.Storage => Choices((await storages.GetStoragesAsync(target, ct)).Where(item => item.Definition.Enabled),
                        item => item.Definition.DisplayName),
                    PackBindingTargetKind.DataSource => Choices((await sources.GetAsync(ct)).Where(item => item.Definition.Enabled),
                        item => item.Definition.DisplayName),
                    PackBindingTargetKind.StoreProfile => Choices((await PagesAsync(stores.ListProfilesAsync, ct)).Where(item => item.Definition.Enabled),
                        item => item.Definition.DisplayName),
                    PackBindingTargetKind.KnowledgeBinding => Choices(await PagesAsync(knowledge.ListBindingsAsync, ct), item => item.Name),
                    _ => []
                };
            }
            catch (AgentstrationApiException exception) when (exception.StatusCode is HttpStatusCode.Forbidden
                or HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
            {
                options[kind] = [];
            }
        }
        return options;

        // Never offer the operational Workspace behind an administrative context.
        bool Visible(ResourceScopeRef? owner) => owner == target || owner == ResourceScopeRef.Instance
            || target.Kind == ResourceScopeKind.Workspace && owner is { Kind: ResourceScopeKind.Tenant } tenant
                && tenant.TargetId == context.TenantId;
        PackTargetChoice[] Choices<T>(IEnumerable<T> resources, Func<T, string> label) where T : Resource =>
            resources.Where(item => Visible(item.ScopeRef))
                .Select(item => new PackTargetChoice($"{item.ScopeRef}|{item.Namespace}:{item.Name}",
                    $"{label(item)} — {item.ScopeRef} · {item.Namespace}/{item.Name}")).ToArray();
    }

    private static async Task<List<T>> PagesAsync<T>(Func<int, int, CancellationToken, Task<PagedResponse<T>>> read, CancellationToken ct)
    {
        var items = new List<T>();
        for (var index = 0; index < 100; index++)
        {
            var page = await read(items.Count, 100, ct);
            items.AddRange(page.Value);
            if (string.IsNullOrEmpty(page.NextLink)) return items;
            if (page.Value.Count == 0) break;
        }
        // Never offer a partial catalog when pagination fails to terminate.
        return [];
    }
}

internal sealed record PackTargetChoice(string Key, string Label);

internal sealed class PackTargetOptions : Dictionary<PackBindingTargetKind, PackTargetChoice[]>
{
    public IReadOnlyList<PackTargetChoice> Choices(PackBindingTargetKind kind) => TryGetValue(kind, out var values) ? values : [];

    public PackTargetChoice? Selected(PackBindingTargetKind kind, string? key) =>
        key is null ? null : Choices(kind).FirstOrDefault(choice => choice.Key == key);

    public bool Satisfies(PackBindingPreview binding, string? selected) =>
        string.IsNullOrWhiteSpace(selected) ? !binding.Required
            : !PackInformationTargets.Supports(binding.TargetKind) || Selected(binding.TargetKind, selected) is not null;
}
