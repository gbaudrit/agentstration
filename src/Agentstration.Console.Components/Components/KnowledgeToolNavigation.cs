using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;
using Agentstration.Web.Console;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Web.Components;

internal static class KnowledgeToolNavigation
{
    private const string SourceName = "agentstration.io/knowledge-source";
    private const string SourceUid = "agentstration.io/knowledge-source-uid";
    private const string SourceScope = "agentstration.io/knowledge-source-scope";
    private const string DefinitionUid = "agentstration.toolDefinitionUid";

    public static async Task<string?> SourceHrefAsync(
        IServiceProvider services, ToolSetResource toolSet, CancellationToken cancellationToken)
    {
        var source = await ResolveSourceAsync(services, toolSet.Metadata, cancellationToken);
        return source is null ? null : SourceHref(services, source);
    }

    public static async Task<(string? Source, string? ToolSet)> ToolHrefsAsync(
        IServiceProvider services, ToolResource tool, CancellationToken cancellationToken)
    {
        if (tool.ScopeRef is not { } owner || tool.Definition.Provider?.Name != AgentstrationToolProvider.Name
            || !tool.Definition.Metadata.TryGetValue(DefinitionUid, out var identity)
            || identity.ValueKind != System.Text.Json.JsonValueKind.String || !identity.TryGetGuid(out var definitionUid)
            || tool.Definition.ExternalId is not { } externalId || tool.Definition.Version is not { } version
            || services.GetService<IToolDefinitionsClient>() is not { } definitions)
            return (null, null);

        var suffix = ".v" + version;
        if (!externalId.EndsWith(suffix, StringComparison.Ordinal) || externalId.Length == suffix.Length)
            return (null, null);

        try
        {
            var name = externalId[..^suffix.Length];
            var definition = (await definitions.GetAsync(owner, name, tool.Namespace, cancellationToken)).Value;
            if (definition.Uid != definitionUid || definition.ScopeRef != owner || definition.Namespace != tool.Namespace || definition.Name != name)
                return (null, null);

            var source = await ResolveSourceAsync(services, definition.Metadata, cancellationToken);
            if (source is null) return (null, null);
            var toolSet = await ToolSetHrefAsync(services, source, owner, cancellationToken);
            return (SourceHref(services, source), toolSet);
        }
        catch (AgentstrationApiException) { return (null, null); }
    }

    private static async Task<KnowledgeSourceResource?> ResolveSourceAsync(
        IServiceProvider services, ResourceMetadata metadata, CancellationToken cancellationToken)
    {
        if (!metadata.Annotations.TryGetValue(SourceName, out var name) || string.IsNullOrWhiteSpace(name)
            || !metadata.Annotations.TryGetValue(SourceUid, out var identity) || !Guid.TryParse(identity, out var uid)
            || services.GetService<IKnowledgeSourcesClient>() is not { } client)
            return null;

        var exact = ResourceScopeRef.TryParse(metadata.Annotations.GetValueOrDefault(SourceScope), out var owner);
        try
        {
            var source = (await (exact
                ? client.GetAsync(owner, metadata.Namespace, name, cancellationToken)
                : client.GetAsync(metadata.Namespace, name, cancellationToken))).Value;
            return source.Uid == uid && source.ScopeRef is not null && (!exact || source.ScopeRef == owner)
                && source.Name == name && source.Namespace == metadata.Namespace ? source : null;
        }
        catch (AgentstrationApiException) { return null; }
    }

    private static async Task<string?> ToolSetHrefAsync(
        IServiceProvider services, KnowledgeSourceResource source, ResourceScopeRef owner, CancellationToken cancellationToken)
    {
        if (services.GetService<IToolSetsClient>() is not { } client) return null;
        var name = source.Name + ".access";
        try
        {
            var toolSet = (await client.GetToolSetAsync(owner, source.Namespace, name, cancellationToken)).Value;
            if (toolSet.ScopeRef != owner || toolSet.Namespace != source.Namespace || toolSet.Name != name
                || !Guid.TryParse(toolSet.Metadata.Annotations.GetValueOrDefault(SourceUid), out var uid) || uid != source.Uid)
                return null;
            return ResourceOwnershipContext.Resource(services, "/tools/sets", name, toolSet.Namespace, owner) + "#versions";
        }
        catch (AgentstrationApiException) { return null; }
    }

    private static string SourceHref(IServiceProvider services, KnowledgeSourceResource source) =>
        ResourceOwnershipContext.Resource(services, "/knowledge-sources", source.Name, source.Namespace, source.ScopeRef) + "&toolsView=published#tools";
}
