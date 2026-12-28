using System.Net;
using Agentstration.Agents;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Components;

public sealed record ResourceQuickAction(string Id, string Icon, string Label, string Href, string TestId, bool Primary = false);

/// <summary>Shares the exact saved snapshot already displayed by the map's inspector.</summary>
internal sealed class ResourceQuickActionPreview
{
    private (ResourcePreviewExpectation Expectation, ConsoleContextSnapshot? Actor, Resource Resource)? snapshot;

    public void Set(ResourcePreviewExpectation? expectation, ConsoleContextSnapshot? actor, Resource? resource) =>
        snapshot = expectation is not null && resource is not null ? (expectation, actor, resource) : null;

    public Resource? Get(ResourcePreviewExpectation expectation, ConsoleContextSnapshot? actor) =>
        snapshot is { } saved && saved.Expectation == expectation && ReferenceEquals(saved.Actor, actor) ? saved.Resource : null;

    public void Clear() => snapshot = null;
}

internal static class ConsoleResourceQuickActions
{
    public static bool Supports(string kind) => kind is AgentResourceKinds.Agent or DataSourceResourceKinds.DataSource;

    public static bool CanEdit(Resource resource, ConsoleContextState context) => !resource.Governance.IsManaged
        && resource.ScopeRef?.Value == context.Current?.SelectedScopeRef && context.HasPermission(AuthorizationPermissions.ResourcesWrite);

    public static bool CanRead(ConsoleContextState context, ResourcePreviewExpectation? expectation) => context.Error is null
        && expectation?.CanRead(context) != false && context.HasPermission(AuthorizationPermissions.ResourcesRead);

    public static string DefinitionHref(string overviewHref) => overviewHref.Length == 0 ? "" : overviewHref.Split('#')[0] + "#definition/configuration";

    public static async Task<IReadOnlyList<ResourceQuickAction>> ResolveAsync(ScopedResourceAddress address, ResourcePreviewExpectation expectation,
        ConsoleContextState context, IServiceProvider services, string overviewHref, ResourceQuickActionPreview preview, CancellationToken token)
    {
        if (!CanRead(context, expectation)) return [];
        var actor = context.Current;
        var resource = preview.Get(expectation, actor);
        if (resource is null)
        {
            resource = address.Kind switch
            {
                AgentResourceKinds.Agent => (await ReadAsync(address, AgentResourceKinds.Agent, context, expectation,
                    ct => services.GetRequiredService<IManagementApiClient>().GetAgentAsync(address.Namespace, address.Name, address.ScopeRef, ct), token)).Resource,
                DataSourceResourceKinds.DataSource => (await ReadAsync(address, DataSourceResourceKinds.DataSource, context, expectation,
                    ct => services.GetRequiredService<IDataSourcesClient>().GetAsync(address.Namespace, address.Name, address.ScopeRef, ct), token)).Resource,
                _ => null
            };
        }
        if (token.IsCancellationRequested || !ReferenceEquals(actor, context.Current) || !CanRead(context, expectation)) return [];

        var definitionHref = DefinitionHref(overviewHref);
        return resource switch
        {
            AgentResource agent => AgentResourceActions.Create(agent, context, services, overviewHref, definitionHref, AgentResourceActions.RunHref(address, expectation.Context)),
            DataSourceResource source => DataSourceResourceActions.Create(source, context, services, overviewHref, definitionHref),
            _ => []
        };
    }

    public static async Task<(T? Resource, ResourceLoadState State)> ReadAsync<T>(ScopedResourceAddress address, string kind,
        ConsoleContextState context, ResourcePreviewExpectation? expectation, Func<CancellationToken, Task<ResourceSnapshot<T>>> read,
        CancellationToken token) where T : Resource
    {
        if (!CanRead(context, expectation)) return (null, new(ResourceLoadStatus.Forbidden));
        if (address.Kind != kind || address.ScopeRef == default) return (null, new(ResourceLoadStatus.Failed));
        try
        {
            var snapshot = await read(token);
            var value = snapshot.Value;
            if (!CanRead(context, expectation) || value.Kind != kind || value.ScopeRef != address.ScopeRef ||
                value.Namespace != address.Namespace || value.Name != address.Name) return (null, new(ResourceLoadStatus.Forbidden));
            if (expectation?.Matches(value.Uid, value.Generation, snapshot.ETag) == false) return (null, new(ResourceLoadStatus.NotFound));
            return (value, new(ResourceLoadStatus.Ready) { HasContent = true });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return (null, new(ResourceLoadStatus.Loading)); }
        catch (Exception exception) when (exception is HttpRequestException or AgentstrationApiException or OperationCanceledException)
        {
            var status = exception is AgentstrationApiException api ? api.StatusCode : (exception as HttpRequestException)?.StatusCode;
            return (null, new(status switch
            {
                HttpStatusCode.NotFound => ResourceLoadStatus.NotFound,
                HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => ResourceLoadStatus.Forbidden,
                _ => ResourceLoadStatus.Failed
            })
            { ErrorId = (exception as AgentstrationApiException)?.ErrorId });
        }
    }
}
