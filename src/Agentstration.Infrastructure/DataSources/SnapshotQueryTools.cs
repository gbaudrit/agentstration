using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Agentstration.Asc.Abstractions;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Schemas;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.DataSources;

internal sealed class SnapshotQueryToolDefinitionProvider : IInternalMcpToolDefinitionProvider
{
    internal const string Name = "datasource.queries.execute-snapshot";
    public InternalMcpToolDefinition Definition => Value;
    internal static InternalMcpToolDefinition Value { get; } = Build();

    private static InternalMcpToolDefinition Build()
    {
        var input = JsonNode.Parse(GovernedDataSourceQueryToolDefinitionProvider.Value.InputSchema.GetRawText())!.AsObject();
        var properties = input["properties"]!.AsObject();
        properties.Remove("acquisition");
        properties.Remove("followCompatible");
        properties["offer"] = new JsonObject { ["type"] = "object" };
        var parameters = properties["request"]!["properties"]!.AsObject();
        parameters.Remove("acquisitionId");
        foreach (var name in new[] { "snapshotId", "artifactId", "contribution", "publishedFrom", "publishedBefore" })
            parameters[name] = new JsonObject { ["type"] = "string", ["maxLength"] = 200 };
        input["required"] = new JsonArray("query", "contract", "offer");
        return new(Name, "Read authorized Knowledge Snapshots",
            "Use only through the reviewed Query relay. Discovery reads metadata only. Content calls never prepare a source.",
            JsonSerializer.SerializeToElement(input), JsonSerializer.SerializeToElement(new { type = "object" }), ExposeThroughMcp: false);
    }

    // Keep the Snapshot result open across compatible releases. Expose only presentation
    // metadata for granted string fields, never the materialized model, examples or defaults.
    internal static JsonElement Output(DataSourceQueryShape shape, DataSourceSnapshotTool offer)
    {
        var fields = new JsonObject();
        if (!offer.Discovery && shape.RowSchema.ValueKind == JsonValueKind.Object
            && shape.RowSchema.TryGetProperty("properties", out var returned) && returned.ValueKind == JsonValueKind.Object)
        {
            foreach (var field in returned.EnumerateObject())
            {
                if (offer.FieldRights is { } rights && !rights.Any(item => item.Name == field.Name && item.Return)) continue;
                if (!StringPresentation.Eligible(field.Value) || !field.Value.TryGetProperty(StringPresentation.Keyword, out _)) continue;
                fields[field.Name] = new JsonObject
                {
                    ["type"] = JsonNode.Parse(field.Value.GetProperty("type").GetRawText()),
                    [StringPresentation.Keyword] = StringPresentation.Read(field.Value)
                };
            }
        }
        if (fields.Count == 0) return JsonSerializer.SerializeToElement(new { type = "object" });
        var value = new { type = "object", properties = fields };
        var documents = new { type = "array", items = new { type = "object", properties = new { value } } };
        var page = new { type = "object", properties = new { documents } };
        var result = new { type = "object", properties = new { page } };
        return JsonSerializer.SerializeToElement(new { type = "object", properties = new { result } });
    }

    internal static JsonElement Input(DataSourceQueryShape shape, DataSourceSnapshotTool offer, AscStructuredIngestionLimits limits)
    {
        var request = JsonNode.Parse(shape.RequestSchema.GetRawText())!.AsObject();
        var properties = request["properties"]!.AsObject();
        properties.Remove("acquisitionId");
        // The immutable relay may advertise future options only within the reviewed field grant.
        // Execution still intersects these rights with the exact admitted release.
        if (offer is { Discovery: false, FollowMajor: true, FieldRights: { } rights })
        {
            properties.Remove("filters");
            properties.Remove("orderby");
            ODataDataSourceQueryProfile.AddOptions(properties, shape.AvailableFields, rights, limits);
        }
        if (offer.Discovery)
        {
            properties.Remove("filters");
            properties.Remove("orderby");
            foreach (var field in new[] { "publishedFrom", "publishedBefore" })
                properties[field] = new JsonObject { ["type"] = "string", ["format"] = "date-time" };
        }
        else if (offer.FixedSnapshotId is null)
        {
            if (offer.Exact)
                properties["snapshotId"] = new JsonObject { ["type"] = "string", ["maxLength"] = 200 };
            properties["contribution"] = JsonSerializer.SerializeToNode(new { type = "string", @enum = offer.Members });
            properties["artifactId"] = new JsonObject { ["type"] = "string", ["maxLength"] = 200 };
        }
        return JsonSerializer.SerializeToElement(new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject { ["request"] = request }
        });
    }
}

internal sealed class SnapshotQueryMcpTool(DataSourceQueryService queries, ICurrentRequestContext current) : IInternalMcpToolHandler
{
    public InternalMcpToolDefinition Definition => SnapshotQueryToolDefinitionProvider.Value;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public async Task<JsonElement?> ExecuteAsync(InternalMcpToolInvocation invocation, CancellationToken ct)
    {
        if (current.AccessMode is not (ControlPlaneAccessMode.Workspace or ControlPlaneAccessMode.Instance or ControlPlaneAccessMode.TenantAdministration)
            || current.Current.PrincipalId != invocation.PrincipalId
            || current.Current.TenantId != invocation.TenantId || current.Current.WorkspaceId != invocation.WorkspaceId.Value
            || invocation.ContextPreparationId is not null)
            throw Invalid("data_source_document_context_mismatch");
        if (invocation.QueryDispatch is not { Publication: { } publication } dispatch)
            throw Invalid("data_source_query_snapshot_tool");
        try
        {
            var input = invocation.Arguments;
            var query = input.GetProperty("query").Deserialize<DataSourceQueryReference>(Json) ?? throw new JsonException();
            var offer = input.GetProperty("offer").Deserialize<DataSourceSnapshotTool>(Json) ?? throw new JsonException();
            var contract = input.GetProperty("contract").GetString() ?? throw new JsonException();
            if (offer.Name != dispatch.Name || offer.Version != dispatch.Version || query.Version is null)
                throw Invalid("data_source_query_snapshot_tool");
            // Published Flows and independent Run Tools keep their exact reviewed relay.
            // Only a version-aware binding may substitute its trusted admission.
            var release = dispatch.Release ?? (invocation.RunId is null ? null : offer.Release);
            var caller = new SnapshotCaller(publication.ToString("N"), invocation.RunId, dispatch.Invocation,
                dispatch.Scope, release, dispatch.Transient, offer.Version, offer.Name);
            var body = input.TryGetProperty("request", out var args) ? args : JsonSerializer.SerializeToElement(new { });
            if (offer.Discovery)
                return await queries.ListSnapshotsAsync(query, body.Deserialize<DataSourceSnapshotSearch>(Json)
                    ?? throw new JsonException(), ct, offer, caller, contract);
            var request = body.Deserialize<DataSourceQueryExecutionRequest>(Json) ?? throw new JsonException();
            var result = await queries.ExecuteAsync(query, request, contract, null, false, null, ct, offer, caller, true);
            return DataSourceQueryMcpTool.SerializeObserved(invocation, current, result);
        }
        catch (DataSourceValidationException e) { throw Invalid(e.Code); }
        catch (DataSourceAcquisitionException e) { throw Invalid(e.Code); }
        catch (Exception e) when (e is ResourceScopeAccessDeniedException or AuthorizationDeniedException)
        { throw Invalid("data_source_query_access_denied"); }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or FormatException or InvalidOperationException)
        { throw Invalid("data_source_query_invalid"); }
    }

    private static ToolDefinitionInvocationException Invalid(string code) =>
        new(code, "The Snapshot selection is unavailable. Check the approved Query, member and current access.");
}
