using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.OData;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Microsoft.OData.Edm;

namespace Agentstration.Infrastructure.DataSources;

internal sealed class ODataDataSourceQueryProfile(AscStructuredIngestionLimits? options = null,
    DataSourceContentOptions? contentOptions = null) : IDataSourceQueryProfile
{
    private readonly AscStructuredIngestionLimits limits = options ?? new();
    private readonly DataSourceContentOptions documentOptions = contentOptions ?? new();
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly string[] Equality = ["eq", "ne"];
    private static readonly string[] Comparison = ["eq", "ne", "lt", "le", "gt", "ge"];

    public DataSourceQueryShape Describe(DataSourceQueryProperties definition, StorageDocumentDescription model)
    {
        try
        {
            if (definition.Selection.Contract.Profile.Id != ODataDocumentProfile.Id) throw Invalid();
            var profile = Profile(model);
            var storedSchema = model.SchemaSnapshot?.Format == SchemaFormatIds.CsdlJson
                ? ODataRecordSchema.ObjectSchema(profile.RootType) : JsonNode.Parse(DocumentSchema.Normalize(model.Schema, limits).GetRawText())!.AsObject();
            var available = profile.RootType.StructuralProperties().Select(property =>
            {
                var schema = storedSchema["properties"]?[property.Name] ?? ODataRecordSchema.PropertySchema(property.Type);
                var kind = property.Type.IsPrimitive() ? property.Type.PrimitiveKind() : EdmPrimitiveTypeKind.None;
                var sort = kind is EdmPrimitiveTypeKind.String or EdmPrimitiveTypeKind.Date or EdmPrimitiveTypeKind.DateTimeOffset
                    or EdmPrimitiveTypeKind.Int32 or EdmPrimitiveTypeKind.Int64 or EdmPrimitiveTypeKind.Decimal or EdmPrimitiveTypeKind.Boolean;
                var operators = kind switch
                {
                    EdmPrimitiveTypeKind.String => new[] { "eq", "ne", "contains", "startswith", "endswith" },
                    EdmPrimitiveTypeKind.Boolean or EdmPrimitiveTypeKind.Guid => Equality,
                    _ when sort => Comparison,
                    _ => []
                };
                return new DataSourceQueryableField(property.Name, JsonSerializer.SerializeToElement(schema, Json), operators, sort);
            }).ToArray();
            var configured = definition.Fields;
            var query = JsonNode.Parse(definition.Query.GetRawText())!.AsObject();
            if (configured is not null)
            {
                if (configured.Select(field => field.Name).Distinct(StringComparer.Ordinal).Count() != configured.Count
                    || configured.Any(field => !available.Any(candidate => candidate.Name == field.Name
                        && (!field.Filter || candidate.FilterOperators.Count > 0) && (!field.Sort || candidate.CanSort))))
                    throw Invalid();
                var selected = available.Where(field => configured.Any(selection => selection.Name == field.Name && selection.Return)).ToArray();
                if (selected.Length == 0) throw Invalid();
                // Omitting $select represents all fields on the exact pinned model, including models wider than the explicit selection bound.
                if (selected.Length == available.Length) query.Remove("$select");
                else query["$select"] = string.Join(',', selected.Select(field => field.Name));
            }
            var effective = JsonSerializer.SerializeToElement(query, Json);
            var parsed = profile.Parse(effective);
            if (parsed.IsAggregate && (definition.Selection.Direct || configured?.Any(field => field.Sort || field.Filter) == true)) throw Invalid();
            var rows = parsed.IsAggregate ? EmptyObject() : ProjectSchema(storedSchema, parsed.Select);
            foreach (var field in configured ?? [])
            {
                if (field.Presentation is not { } preference) continue;
                if (!field.Return || !StringPresentation.IsChoice(preference)
                    || rows["properties"]?[field.Name] is not JsonObject target
                    || !StringPresentation.Eligible(JsonSerializer.SerializeToElement(target, Json))) throw Invalid();
                target[StringPresentation.Keyword] = preference;
            }
            if (definition.Selection.Direct) rows["additionalProperties"] = false;
            var groups = parsed.IsAggregate ? GroupSchema(parsed) : null;
            return new(effective, JsonSerializer.SerializeToElement(rows, Json),
                groups is null ? null : JsonSerializer.SerializeToElement(groups, Json),
                JsonSerializer.SerializeToElement(RequestSchema(available, configured,
                    !definition.Selection.Direct && definition.Selection.StorePublication is null, model.Policy.MaximumPageSize), Json),
                JsonSerializer.SerializeToElement(ResultSchema(rows, groups), Json), available)
            {
                MaterializedSchema = JsonSerializer.SerializeToElement(storedSchema, Json)
            };
        }
        catch (AscException) { throw Invalid(); }
    }

    public JsonElement Apply(DataSourceQueryProperties definition, DataSourceQueryShape? shape, DataSourceQueryExecutionRequest request)
    {
        if (request.Filters is not { Count: > 0 } && request.Orderby is not { Count: > 0 })
            return shape?.Query ?? definition.Query;
        if (shape is null || definition.Fields is not { } fields || shape.GroupSchema is not null
            || request.Orderby?.Count > limits.MaximumODataSortKeys || request.Filters?.Count > limits.MaximumODataFilterClauses) throw Invalid();
        var query = JsonNode.Parse(shape.Query.GetRawText())!.AsObject();
        if (request.Filters is { Count: > 0 } filters)
        {
            var clauses = new List<string>();
            if (query["$filter"]?.GetValue<string>() is { } original) clauses.Add($"({original})");
            foreach (var filter in filters)
            {
                var field = shape.AvailableFields.SingleOrDefault(field => field.Name == filter.Field);
                if (field is null || !fields.Any(value => value.Name == filter.Field && value.Filter)
                    || !field.FilterOperators.Contains(filter.Operator, StringComparer.Ordinal)) throw Invalid();
                var literal = Literal(filter.Value, field.Schema, definition.Selection.Direct);
                clauses.Add(filter.Operator is "contains" or "startswith" or "endswith"
                    ? $"{filter.Operator}({field.Name},{literal})" : $"({field.Name} {filter.Operator} {literal})");
            }
            query["$filter"] = string.Join(" and ", clauses);
        }
        if (request.Orderby is { Count: > 0 } order)
        {
            if (order.Select(item => item.Field).Distinct(StringComparer.Ordinal).Count() != order.Count
                || order.Any(item => item.Direction is not ("asc" or "desc")
                    || !fields.Any(field => field.Name == item.Field && field.Sort)
                    || !shape.AvailableFields.Any(field => field.Name == item.Field && field.CanSort))) throw Invalid();
            query["$orderby"] = string.Join(',', order.Select(item => $"{item.Field} {item.Direction}"));
        }
        if (query["$filter"]?.GetValue<string>().Length > limits.MaximumODataFilterCharacters
            || query["$orderby"]?.GetValue<string>().Length > limits.MaximumODataOrderByCharacters) throw Invalid();
        return JsonSerializer.SerializeToElement(query, Json);
    }

    public StorageDocumentPage Evaluate(StorageDocumentDescription model, JsonElement query, JsonElement records, int offset, int pageSize)
    {
        try
        {
            var profile = Profile(model);
            var parsed = profile.Parse(query);
            if (parsed.Select.Count == 0)
                parsed = parsed with { Select = profile.RootType.StructuralProperties().Select(property => new[] { property.Name }).ToArray() };
            if (parsed.IsAggregate || records.ValueKind != JsonValueKind.Array) throw Invalid();
            var documents = records.EnumerateArray().Select((value, ordinal) => new AscDocument(
                ordinal.ToString("D10", System.Globalization.CultureInfo.InvariantCulture), AscStructuredEvidence.Digest(value), value))
                .Where(record => parsed.Filter is null || ODataDocumentQuery.Evaluate(parsed.Filter, record.Value) is true).ToList();
            if (parsed.Sort.Count > 0) documents.Sort(parsed.CompareDocuments);
            var page = documents.Skip(offset).Take(pageSize).Select(parsed.Project)
                .Select(record => new StorageDocumentValue(record.Id, record.Revision, record.Value)).ToArray();
            return new(page, [], offset + page.Length < documents.Count ? (offset + page.Length).ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
        }
        catch (AscException) { throw Invalid(); }
    }

    private ODataDocumentProfile Profile(StorageDocumentDescription model)
    {
        if (model.SchemaSnapshot?.Format != SchemaFormatIds.CsdlJson) return new(model.Schema, limits);
        var report = BuiltinCsdlJsonFormatHandler.Parse(model.SchemaSnapshot.Content, model.SchemaSnapshot.Dialect, CancellationToken.None, out var edm);
        var set = model.EntitySet is { } name ? edm?.EntityContainer?.FindEntitySet(name) : edm?.EntityContainer?.EntitySets().SingleOrDefault();
        return report.IsValid && edm is not null && set is not null ? new(model.SchemaSnapshot.Content, edm, set, limits) : throw Invalid();
    }

    private static JsonObject EmptyObject() => new() { ["type"] = "object", ["properties"] = new JsonObject(), ["additionalProperties"] = false };

    private static JsonObject ProjectSchema(JsonObject model, IReadOnlyList<string[]> paths)
    {
        if (paths.Count == 0) return model.DeepClone().AsObject();
        var result = EmptyObject();
        var mandatory = new JsonArray();
        foreach (var group in paths.GroupBy(path => path[0], StringComparer.Ordinal))
        {
            var original = model["properties"]?[group.Key]?.AsObject() ?? throw Invalid();
            result["properties"]![group.Key] = group.Any(path => path.Length == 1) ? original.DeepClone()
                : ProjectSchema(original, group.Select(path => path[1..]).ToArray());
            if (model["required"] is JsonArray required && required.Any(name => name?.GetValue<string>() == group.Key)
                && (group.Any(path => path.Length == 1) || original["type"]?.ToJsonString() == "\"object\"")) mandatory.Add(group.Key);
        }
        result["required"] = mandatory;
        return result;
    }

    private static JsonObject GroupSchema(ODataDocumentQuery parsed)
    {
        var schema = EmptyObject();
        var properties = schema["properties"]!.AsObject();
        foreach (var grouping in parsed.GroupBy)
        {
            var current = properties;
            foreach (var segment in grouping.Path[..^1])
            {
                current[segment] ??= EmptyObject();
                current = current[segment]!["properties"]!.AsObject();
            }
            current[grouping.Path[^1]] = ODataRecordSchema.PropertySchema(grouping.Expression.TypeReference!);
        }
        foreach (var aggregate in parsed.Aggregates)
            properties[aggregate.Alias] = aggregate.Method == "VirtualPropertyCount" ? new JsonObject { ["type"] = "integer" }
                : aggregate.Method == "Sum" ? new JsonObject { ["type"] = new JsonArray("number", "null") }
                : ODataRecordSchema.PropertySchema(aggregate.Expression.TypeReference!);
        return schema;
    }

    private static object ResultSchema(JsonObject rows, JsonObject? groups) => new
    {
        type = "object",
        properties = new
        {
            result = new
            {
                type = "object",
                properties = new
                {
                    page = new
                    {
                        type = "object",
                        properties = new
                        {
                            documents = new { type = "array", items = new { type = "object", properties = new { id = new { type = "string" }, revision = new { type = "string" }, value = rows }, required = new[] { "id", "revision", "value" } } },
                            groups = new { type = "array", items = groups ?? EmptyObject() }
                        },
                        required = new[] { "documents", "groups" }
                    }
                },
                required = new[] { "page" }
            }
        },
        required = new[] { "result" }
    };

    private JsonObject RequestSchema(IReadOnlyList<DataSourceQueryableField> available,
        IReadOnlyList<DataSourceQueryField>? fields, bool allowAcquisition, int maximumPageSize)
    {
        var schema = EmptyObject();
        var properties = schema["properties"]!.AsObject();
        properties["pageSize"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = maximumPageSize };
        if (allowAcquisition) properties["acquisitionId"] = new JsonObject { ["type"] = "string", ["maxLength"] = 128 };
        properties["cursor"] = new JsonObject { ["type"] = "string", ["maxLength"] = documentOptions.NamedQueryMaximumCursorCharacters };
        AddOptions(properties, available, fields, limits);
        return schema;
    }

    internal static void AddOptions(JsonObject properties, IReadOnlyList<DataSourceQueryableField> available,
        IReadOnlyList<DataSourceQueryField>? fields, AscStructuredIngestionLimits limits)
    {
        var filters = available.Where(field => fields?.Any(option => option.Name == field.Name && option.Filter) == true).ToArray();
        var sort = available.Where(field => fields?.Any(option => option.Name == field.Name && option.Sort) == true).ToArray();
        if (filters.Length > 0) properties["filters"] = JsonSerializer.SerializeToNode(new
        {
            type = "array",
            maxItems = limits.MaximumODataFilterClauses,
            items = ExclusiveUnion(filters.Select(field => JsonSerializer.SerializeToElement(new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "field", "operator", "value" },
                properties = new { field = new { type = "string", @enum = new[] { field.Name } }, @operator = new { type = "string", @enum = field.FilterOperators }, value = field.Schema }
            }, Json)).ToArray())
        }, Json);
        if (sort.Length > 0) properties["orderby"] = JsonSerializer.SerializeToNode(new
        {
            type = "array",
            maxItems = limits.MaximumODataSortKeys,
            items = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "field" },
                properties = new
                {
                    field = new { type = "string", @enum = sort.Select(value => value.Name).ToArray() },
                    direction = new { type = "string", @enum = new[] { "asc", "desc" } }
                }
            }
        }, Json);
    }

    private static JsonElement ExclusiveUnion(JsonElement[] branches)
    {
        const int maximumBranches = 8;
        // The field names make the branches disjoint. A bounded tree preserves the exact contract for wide models.
        while (branches.Length > maximumBranches)
            branches = branches.Chunk(maximumBranches).Select(chunk => JsonSerializer.SerializeToElement(new { oneOf = chunk }, Json)).ToArray();
        return JsonSerializer.SerializeToElement(new { oneOf = branches }, Json);
    }

    private string Literal(JsonElement value, JsonElement schema, bool direct)
    {
        if (!schema.TryGetProperty("type", out var type)) throw Invalid();
        var types = type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(item => item.GetString()).ToArray() : [type.GetString()];
        if (value.ValueKind == JsonValueKind.Null && types.Contains("null")) return "null";
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False && types.Contains("boolean")) return value.GetRawText();
        if (value.ValueKind == JsonValueKind.Number && ((types.Contains("integer") && value.TryGetInt64(out _))
            || (types.Contains("number") && value.TryGetDecimal(out _)))) return value.GetRawText();
        if (value.ValueKind != JsonValueKind.String || !types.Contains("string")) throw Invalid();
        var text = value.GetString()!;
        if (text.Length > limits.MaximumODataFilterValueCharacters || text.Any(char.IsControl)) throw Invalid();
        var format = schema.TryGetProperty("format", out var declared) ? declared.GetString() : null;
        var temporalOrGuid = format switch
        {
            "uuid" => Guid.TryParseExact(text, "D", out _),
            "date" => DateOnly.TryParseExact(text, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _),
            "date-time" => value.TryGetDateTimeOffset(out _),
            _ => (bool?)null
        };
        if (temporalOrGuid == false) throw Invalid();
        return temporalOrGuid == true && !direct ? text : "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    private static DataSourceValidationException Invalid() => new("data_source_query_invalid", "The fields or options are unsupported by the Query profile.");
}
