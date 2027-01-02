using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Functions;
using Agentstration.Functions.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

internal static class RssTransformationTestData
{
    public static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
    public static IReadOnlyList<BootstrapResourceDocument> Declarations => Read("rss-2-0-schemas");
    public static BootstrapResourceDocument Exposure => Read("rss-2-0-functions").Single();
    public static BootstrapResourceDocument Flow => Read("rss-2-0-flow").Single();
    public static ExposeTransformationSchemaRequest Request(ResourceScopeRef owner) => new("rss-2-0-xml-to-json", "RSS 2.0 XML to JSON", "1.0.0",
        new() { Name = "rss-2-0-mapping", Version = "1.0.0" }, owner, ResourceNamespace.Default);

    public static string Feed(int count) => """
        <rss version="2.0" xmlns:dc="http://purl.org/dc/elements/1.1/"><channel><generator>Fixture generator</generator><description>Deterministic RSS 2.0 fixture</description><title>Synthetic feed</title><link>https://example.test/news</link>
        """ + string.Concat(Enumerable.Range(0, count).Select(index => $"""
        <item><link>https://example.test/news/{index}</link><guid isPermaLink="false">opaque:{index}:not-a-uuid</guid><title>Item {index}</title><description><![CDATA[<p>HTML stays data</p>]]></description><pubDate>Tue, 17 Nov 2026 11:30:00 +0100</pubDate><source url="https://example.test/source">Source</source><dc:creator>Author {index}</dc:creator></item>
        """)) + "</channel></rss>";

    public static JsonElement NantesAlerts(int count, string titlePrefix = "") =>
        JsonSerializer.SerializeToElement(new
        {
            total_count = count,
            results = Enumerable.Range(0, count).Select(index => new
            {
                id = $"alerte-{index}",
                titre = $"{titlePrefix}Alerte {index}",
                detail = "<p>Message d'alerte</p>",
                importance = "information",
                debut = "2026-11-17T10:00:00Z",
                fin = "2026-11-17T12:00:00Z",
                status = "active",
                lieu_nom_complet = (string?)null,
                lieu_adresse = (string?)null,
                lieu_ville = "Nantes",
                lieu_codepostal = (int?)44000,
                lieu_quartier = (string?)null,
                lieu_theme = (string?)null,
                lieu_categorie = (string?)null,
                lieu_type = (string?)null,
                lieu_site_web = (string?)null,
                geolocalisation = new { lon = -1.55, lat = 47.21 }
            }).ToArray()
        });

    public static async Task<TransformationFunctionResource> CreateAsync(IServiceProvider services, ResourceScopeRef owner)
    {
        var operation = Operation(owner);
        var handler = services.GetServices<IBootstrapResourceHandler>().Single(h => h.Kind == "Schema");
        foreach (var document in Declarations) await handler.ApplyAsync(document, operation, default);
        return (await services.GetRequiredService<TransformationFunctionService>().ExposeAsync(Request(owner), default)).Value;
    }

    public static BootstrapResourceOperationContext Operation(ResourceScopeRef owner) => owner.Kind switch
    {
        ResourceScopeKind.Instance => new("rss", Path.GetTempPath(), BootstrapProfileScope.Instance),
        ResourceScopeKind.Tenant => new("rss", Path.GetTempPath(), BootstrapProfileScope.Tenant, new(TenantId: owner.TargetId)),
        ResourceScopeKind.Workspace => new("rss", Path.GetTempPath(), BootstrapProfileScope.Workspace, new(WorkspaceId: owner.TargetId)),
        _ => throw new ArgumentOutOfRangeException(nameof(owner))
    };

    public static string ProfilesPath
    {
        get
        {
            foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
                for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
                {
                    var profiles = Path.Combine(directory.FullName, "deploy", "bootstrap", "profiles");
                    if (File.Exists(Path.Combine(directory.FullName, "Agentstration.slnx")) && Directory.Exists(profiles))
                        return profiles;
                }
            throw new InvalidOperationException("Repository Bootstrap profiles not found.");
        }
    }

    public static IReadOnlyList<BootstrapResourceDocument> Read(string profile)
    {
        return Directory.GetFiles(Path.Combine(ProfilesPath, profile), "*.yaml")
            .Where(path => Path.GetFileName(path) != "profile.yaml").Order(StringComparer.Ordinal)
            .SelectMany(path => ResourceManifestSerializer.FromYamlDocuments<BootstrapResourceDocument>(File.ReadAllText(path))).ToArray();
    }

    public static IReadOnlyList<BootstrapResourceDocument> ReadNantesForInstanceFixture()
    {
        using var pack = ZipFile.OpenRead(Path.Combine(ProfilesPath, "rss-2-0-complete", "nantes.pack.zip"));
        return pack.Entries.Where(entry => entry.FullName.StartsWith("profiles/nantes/common/", StringComparison.Ordinal)
                || entry.FullName.StartsWith("profiles/nantes/ollama/", StringComparison.Ordinal))
            .OrderBy(entry => !entry.FullName.Contains("/ollama/", StringComparison.Ordinal))
            .ThenBy(entry => entry.FullName, StringComparer.Ordinal)
            .Select(entry =>
            {
                using var stream = entry.Open();
                var document = JsonNode.Parse(stream)!;
                UseDefaultNamespace(document);
                return ResourceManifestSerializer.FromJson<BootstrapResourceDocument>(document.ToJsonString());
            }).ToArray();

        static void UseDefaultNamespace(JsonNode node)
        {
            if (node is JsonArray array)
                foreach (var item in array.OfType<JsonNode>()) UseDefaultNamespace(item);
            if (node is not JsonObject fields) return;
            if (fields["namespace"] is JsonValue ns && ns.TryGetValue<string>(out var name) && name == "agentstration.nantes")
                fields["namespace"] = ResourceNamespace.Default.Value;
            foreach (var (_, value) in fields)
                if (value is not null) UseDefaultNamespace(value);
        }
    }
}
