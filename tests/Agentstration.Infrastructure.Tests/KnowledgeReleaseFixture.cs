using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Tests;

/// <summary>Exact Query publications for deterministic Knowledge admission and retained Snapshot tests. No acquisition.</summary>
internal sealed class KnowledgeReleaseFixture(MemoryResourceStore resources, KnowledgeDefinitionService definitions,
    ScopedResourceAddress address, string projection, Guid projectionUid, string source, Guid sourceUid,
    IReadOnlyList<string> members, string unit = "articles")
{
    public async Task<KnowledgeVersionResource> PublishAsync(string version, bool current = true, bool exact = true,
        bool discovery = true, bool sort = false, bool filter = false, string fieldType = "string", bool addTool = false,
        string? wrongDigest = null, bool additionalCurrent = false)
    {
        var scope = address.ScopeRef;
        var ns = address.Namespace;
        var owner = await resources.GetExactAsync<KnowledgeResource>(address, default)
            ?? await definitions.CreateAsync(new(address.Name, new("Reading", [new(unit, "Public titles", true, new([new("query")]))]),
                scope, ns), default);
        var queryAddress = new ScopedResourceAddress(scope, ns, DataSourceResourceKinds.DataSourceQuery, "titles");
        var queryUid = (await resources.GetExactAsync<DataSourceQueryResource>(queryAddress, default))?.Value.Uid ?? Guid.NewGuid();
        var fields = new[] { new DataSourceQueryField("title", true, filter, sort) };
        var policy = new DataSourceSnapshotPolicy(address.Name, unit, KnowledgeDefinitionService.Major(version), members, current, exact)
        {
            KnowledgeUid = owner.Value.Uid,
            Projection = projection,
            ProjectionUid = projectionUid,
            Discovery = discovery
        };
        var properties = new DataSourceQueryProperties
        {
            DisplayName = "Titles",
            Snapshot = policy,
            Query = JsonSerializer.SerializeToElement(new { }),
            Fields = fields,
            Selection = new()
            {
                Source = new(source, scope, ns),
                SourceUid = sourceUid,
                AcquisitionScope = scope,
                Contract = new(new("odata/4.01", "4.01", "json", "model-" + fieldType))
            }
        };
        resources.Add(new DataSourceQueryResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = scope,
            Uid = queryUid,
            Generation = 1,
            Kind = queryAddress.Kind,
            Metadata = new() { Name = queryAddress.Name, Namespace = ns },
            Definition = properties
        });
        var publicationAddress = new ScopedResourceAddress(scope, ns, DataSourceResourceKinds.DataSourceQueryVersion,
            DataSourceSnapshotPolicy.VersionName(queryAddress.Name, version));
        var schema = JsonSerializer.SerializeToElement(new { type = fieldType });
        var query = (await resources.GetExactAsync<DataSourceQueryVersionResource>(publicationAddress, default))?.Value ?? new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = scope,
            Uid = Guid.NewGuid(),
            Generation = 1,
            Kind = publicationAddress.Kind,
            Metadata = new() { Name = publicationAddress.Name, Namespace = ns },
            QueryUid = queryUid,
            QueryName = queryAddress.Name,
            QueryGeneration = 1,
            Version = version,
            Definition = properties,
            ContractDigest = DataSourceQueryService.Contract(properties),
            DefinitionDigest = DataSourceQueryService.Digest(properties),
            PublishedAt = DateTimeOffset.UnixEpoch,
            Shape = new(properties.Query, schema, null, schema, schema, [new("title", schema, ["eq"], true)])
        };
        resources.Add(query);
        var major = policy.Major;
        var tools = new List<KnowledgeReleaseTool> { new("SearchArticles" + major, version, "", current, exact) };
        if (discovery) tools.Add(new("Discover" + major, version, "", false, false) { Discovery = true });
        if (addTool) tools.Add(new("Additional", version, "", false, true));
        if (additionalCurrent) tools.Add(new("CountArticles" + major, version, "", true, false));
        var operation = new KnowledgeReleaseOperation(unit, query.QueryName, version, wrongDigest ?? query.DefinitionDigest,
            query.ContractDigest, KnowledgeDefinitionService.ModelDigest(query), fields, members, current, exact, tools)
        { Discovery = discovery };
        var saved = await definitions.UpdateAsync(address, owner.Value.Definition with { Manifest = new([operation]) }, owner.ETag, default);
        return (await definitions.PublishAsync(address, version, saved.ETag, default)).Value;
    }
}
