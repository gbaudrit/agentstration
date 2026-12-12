using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using Microsoft.OData;
using Microsoft.OData.Edm;
using Microsoft.OData.UriParser;
using Microsoft.OData.UriParser.Aggregation;

namespace Agentstration.Asc.OData;

/// <summary>The standard parser owns grammar and binding; this adapter rejects unsupported constructs.</summary>
public sealed class ODataDocumentProfile
{
    public const string Id = "odata/4.01";
    public const string Version = "1.0";
    public const string Encoding = "odata-options+json";
    private readonly IEdmModel model;
    private readonly AscStructuredIngestionLimits limits;
    private readonly IEdmStructuredType root;
    private readonly IEdmNavigationSource? source;
    public JsonElement Schema { get; }
    public IEdmStructuredType RootType => root;
    public AscQueryProfileDescriptor Descriptor { get; }

    public ODataDocumentProfile(JsonElement schema, AscStructuredIngestionLimits? limits = null)
    {
        this.limits = limits ?? new();
        DocumentModel.ValidateSchema(schema, limits: this.limits);
        Schema = schema.Clone();
        var legacy = new EdmModel();
        model = legacy;
        root = BuildType(legacy, DocumentSchema.Normalize(schema, this.limits), "Document", 0);
        Descriptor = Describe(AscDocumentValidation.Digest(schema));
    }

    public ODataDocumentProfile(JsonElement csdl, IEdmModel model, IEdmEntitySet entitySet, AscStructuredIngestionLimits? limits = null)
    {
        this.limits = limits ?? new();
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(entitySet);
        Schema = csdl.Clone();
        this.model = model;
        root = entitySet.EntityType;
        source = entitySet;
        Descriptor = Describe(AscStructuredEvidence.Digest(csdl));
    }

    private AscQueryProfileDescriptor Describe(string modelDigest) =>
        new(new(Id, Version, Encoding, modelDigest),
            "OData 4.01 URL conventions; Data Aggregation 4.0",
            ["filter", "orderby", "select", "any", "all", "in", "count", "sum", "min", "max", "groupby", "unicode-codepoint-order"],
            JsonSerializer.SerializeToElement(new
            {
                type = "object",
                additionalProperties = false,
                properties = new Dictionary<string, object>
                {
                    ["$filter"] = new { type = "string", maxLength = limits.MaximumODataFilterCharacters },
                    ["$orderby"] = new { type = "string", maxLength = limits.MaximumODataOrderByCharacters },
                    ["$select"] = new { type = "string", maxLength = limits.MaximumODataSelectCharacters },
                    ["$apply"] = new { type = "string", maxLength = limits.MaximumODataApplyCharacters }
                }
            }), limits.MaximumODataExpressionNodes);

    public ODataDocumentQuery Parse(JsonElement value)
    {
        AscValidation.Require(value.ValueKind == JsonValueKind.Object && value.GetRawText().Length <= limits.MaximumODataQueryCharacters,
            "invalid_query", "OData options must be a bounded object.");
        try { AscDocumentValidation.ValidateJson(value, limits); }
        catch (AscException error) when (error.Code is "invalid_request" or "unsupported_value")
        {
            throw new AscException("invalid_query", "OData options must be unique names with supported string values.");
        }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
        {
            var maximum = property.Name switch
            {
                "$filter" => limits.MaximumODataFilterCharacters,
                "$orderby" => limits.MaximumODataOrderByCharacters,
                "$select" => limits.MaximumODataSelectCharacters,
                "$apply" => limits.MaximumODataApplyCharacters,
                _ => throw new AscException("unsupported_query", "Supported OData options are $filter, $orderby, $select and $apply.")
            };
            AscValidation.Require(property.Value.ValueKind == JsonValueKind.String,
                "invalid_query", $"{property.Name} must be a string. Omit an unused option.");
            AscValidation.Require(property.Value.GetString()!.Length is > 0 && property.Value.GetString()!.Length <= maximum,
                "invalid_query", $"{property.Name} must be a non-empty expression within its size limit.");
            options.Add(property.Name, property.Value.GetString()!);
        }
        try
        {
            var parser = new ODataQueryOptionParser(model, root, source, options);
            parser.Settings.MaximumExpansionDepth = 0;
            parser.Settings.MaximumExpansionCount = 0;
            var filter = ParseOption("$filter", parser.ParseFilter)?.Expression;
            var sort = new List<ODataSort>();
            for (var order = ParseOption("$orderby", parser.ParseOrderBy); order is not null; order = order.ThenBy)
            {
                AscValidation.Require(sort.Count < limits.MaximumODataSortKeys, "limit_exceeded", $"At most {limits.MaximumODataSortKeys} sort keys are supported.");
                sort.Add(new(order.Expression, order.Direction == OrderByDirection.Descending));
            }
            var selected = new List<string[]>();
            var select = ParseOption("$select", parser.ParseSelectAndExpand);
            if (select is not null)
                foreach (var item in select.SelectedItems)
                {
                    AscValidation.Require(item is PathSelectItem, "unsupported_query", "Only explicit property selection is supported.");
                    var path = ((PathSelectItem)item).SelectedPath.Select(segment => segment.Identifier).ToArray();
                    AscValidation.Require(selected.Count < limits.MaximumODataSelectedFields && path.Length <= limits.MaximumODataSelectionDepth, "limit_exceeded", "Selection exceeds its limits.");
                    selected.Add(path);
                }
            var groups = new List<ODataGroup>(); var aggregates = new List<ODataAggregate>();
            var apply = ParseOption("$apply", parser.ParseApply);
            if (apply is not null)
            {
                AscValidation.Require(sort.Count == 0 && selected.Count == 0, "unsupported_query", "Aggregate ordering/selection is not implemented.");
                var transforms = apply.Transformations.ToArray();
                AscValidation.Require(transforms.Length == 1, "unsupported_query", "Only one aggregate or groupby transformation is supported.");
                AggregateTransformationNode? aggregate;
                if (transforms[0] is GroupByTransformationNode grouped)
                {
                    foreach (var group in grouped.GroupingProperties) AddGroups(group, [], groups);
                    aggregate = grouped.ChildTransformations as AggregateTransformationNode;
                }
                else aggregate = transforms[0] as AggregateTransformationNode;
                AscValidation.Require(aggregate is not null && groups.Count <= limits.MaximumODataGroupKeys, "unsupported_query", "A bounded aggregate is required.");
                foreach (var expression in aggregate.AggregateExpressions)
                {
                    AscValidation.Require(expression is AggregateExpression, "unsupported_query", "Unsupported aggregate expression.");
                    var expressionValue = (AggregateExpression)expression;
                    AscValidation.Require(expressionValue.Method is AggregationMethod.VirtualPropertyCount or AggregationMethod.Sum
                        or AggregationMethod.Min or AggregationMethod.Max, "unsupported_query", "Unsupported aggregation method.");
                    AscValidation.Require(aggregates.Count < limits.MaximumODataAggregates && expressionValue.Alias.Length <= limits.MaximumODataAggregateAliasCharacters,
                        "limit_exceeded", "Aggregate count/alias exceeds its bound.");
                    aggregates.Add(new(expressionValue.Alias, expressionValue.Method.ToString(), expressionValue.Expression));
                }
            }
            var result = new ODataDocumentQuery(filter, sort, selected, groups, aggregates);
            result.Validate(limits);
            return result;
        }
        catch (ODataException) { throw new AscException("invalid_query", "The query is invalid for the declared OData model/profile."); }
    }

    private static T ParseOption<T>(string option, Func<T> parse)
    {
        try { return parse(); }
        catch (ODataException)
        {
            var help = option == "$filter"
                ? "Use a Boolean expression on declared fields, for example field eq value. Omit an unused filter."
                : "Use the declared fields and operations of the selected entity set.";
            throw new AscException("invalid_query", $"{option} is invalid for the adopted OData model. {help}");
        }
    }

    private static void AddGroups(GroupByPropertyNode node, string[] parent, List<ODataGroup> groups)
    {
        var path = parent.Append(node.Name).ToArray();
        if (node.ChildTransformations.Count > 0)
            foreach (var child in node.ChildTransformations) AddGroups(child, path, groups);
        else groups.Add(new(path, node.Expression));
    }

    private static EdmComplexType BuildType(EdmModel model, JsonElement schema, string name, int depth)
    {
        AscValidation.Require(depth <= 8 && schema.ValueKind == JsonValueKind.Object, "invalid_schema", "The query schema exceeds its supported shape.");
        var type = new EdmComplexType("Asc", name, null, false, true); model.AddElement(type);
        if (schema.TryGetProperty("properties", out var properties))
        {
            AscValidation.Require(properties.ValueKind == JsonValueKind.Object && properties.EnumerateObject().Count() <= 32,
                "invalid_schema", "Too many queryable properties.");
            foreach (var property in properties.EnumerateObject())
            {
                AscValidation.Require(property.Name.Length <= 64 && property.Name.Length > 0
                    && (char.IsAsciiLetter(property.Name[0]) || property.Name[0] == '_')
                    && property.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'),
                    "invalid_schema", "OData declared property names must be identifiers.");
                type.AddStructuralProperty(property.Name, TypeReference(model, property.Value, name + "_" + property.Name, depth + 1));
            }
        }
        return type;
    }
    private static IEdmTypeReference TypeReference(EdmModel model, JsonElement schema, string name, int depth)
    {
        var kind = DocumentModel.Type(schema);
        return kind switch
        {
            "object" => new EdmComplexTypeReference(BuildType(model, schema, name, depth), true),
            "array" when schema.TryGetProperty("items", out var item) => new EdmCollectionTypeReference(new EdmCollectionType(TypeReference(model, item, name + "Item", depth + 1))),
            "number" or "integer" => EdmCoreModel.Instance.GetDecimal(true),
            "boolean" => EdmCoreModel.Instance.GetBoolean(true),
            "string" => EdmCoreModel.Instance.GetString(true),
            _ => throw new AscException("invalid_schema", "Every queryable schema node requires a supported type.")
        };
    }
}

public sealed record ODataSort(SingleValueNode Expression, bool Descending);
public sealed record ODataGroup(string[] Path, SingleValueNode Expression);
public sealed record ODataAggregate(string Alias, string Method, SingleValueNode Expression);
public sealed record ODataDocumentPosition(string Id, IReadOnlyList<JsonElement> Values);

/// <summary>A profile-specific bound parser tree; this is not a generic ASC wire AST.</summary>
public sealed record ODataDocumentQuery(SingleValueNode? Filter, IReadOnlyList<ODataSort> Sort,
    IReadOnlyList<string[]> Select, IReadOnlyList<ODataGroup> GroupBy, IReadOnlyList<ODataAggregate> Aggregates)
{
    public bool IsAggregate => Aggregates.Count > 0;
    public void Validate(AscStructuredIngestionLimits? options = null)
    {
        var limits = options ?? new();
        var nodes = 0;
        string? activeRange = null;
        void Visit(QueryNode node, int depth)
        {
            AscValidation.Require(++nodes <= limits.MaximumODataExpressionNodes && depth <= limits.MaximumODataExpressionDepth, "limit_exceeded", "The query expression exceeds its complexity bound.");
            switch (node)
            {
                case ConstantNode constant:
                    AscValidation.Require(constant.Value is null or string or bool or decimal or int or long or double or float or Guid or DateTimeOffset
                        || constant.TypeReference?.PrimitiveKind() == EdmPrimitiveTypeKind.Date,
                        "unsupported_query", "Unsupported literal type."); break;
                case ConvertNode convert:
                    AscValidation.Require(convert.TypeReference.IsPrimitive(), "unsupported_query", "Unsupported conversion.");
                    Visit(convert.Source, depth + 1); break;
                case BinaryOperatorNode binary:
                    AscValidation.Require(binary.OperatorKind is BinaryOperatorKind.And or BinaryOperatorKind.Or
                        or BinaryOperatorKind.Equal or BinaryOperatorKind.NotEqual or BinaryOperatorKind.GreaterThan
                        or BinaryOperatorKind.GreaterThanOrEqual or BinaryOperatorKind.LessThan or BinaryOperatorKind.LessThanOrEqual,
                        "unsupported_query", "Unsupported binary operator.");
                    Visit(binary.Left, depth + 1); Visit(binary.Right, depth + 1); break;
                case UnaryOperatorNode unary when unary.OperatorKind == UnaryOperatorKind.Not:
                    Visit(unary.Operand, depth + 1); break;
                case SingleValuePropertyAccessNode property: Visit(property.Source, depth + 1); break;
                case SingleValueOpenPropertyAccessNode property: Visit(property.Source, depth + 1); break;
                case SingleComplexNode complex: Visit(complex.Source, depth + 1); break;
                case CollectionPropertyAccessNode collection: Visit(collection.Source, depth + 1); break;
                case CollectionComplexNode collection: Visit(collection.Source, depth + 1); break;
                case ResourceRangeVariableReferenceNode reference:
                    AscValidation.Require(activeRange is null || reference.Name == activeRange, "unsupported_query", "Outer lambda captures are unsupported."); break;
                case NonResourceRangeVariableReferenceNode reference:
                    AscValidation.Require(activeRange is null || reference.Name == activeRange, "unsupported_query", "Outer lambda captures are unsupported."); break;
                case AnyNode any:
                    AscValidation.Require(activeRange is null, "unsupported_query", "Nested lambdas are unsupported.");
                    Visit(any.Source, depth + 1); activeRange = any.CurrentRangeVariable?.Name ?? "$empty";
                    Visit(any.Body, depth + 1); activeRange = null; break;
                case AllNode all:
                    AscValidation.Require(activeRange is null, "unsupported_query", "Nested lambdas are unsupported.");
                    Visit(all.Source, depth + 1); activeRange = all.CurrentRangeVariable?.Name ?? "$empty";
                    Visit(all.Body, depth + 1); activeRange = null; break;
                case SingleValueFunctionCallNode function when function.Name is "contains" or "startswith" or "endswith":
                    AscValidation.Require(function.Parameters.Count() == 2, "unsupported_query", "Unsupported function arity.");
                    foreach (var parameter in function.Parameters) Visit(parameter, depth + 1); break;
                case InNode inside: Visit(inside.Left, depth + 1); Visit(inside.Right, depth + 1); break;
                case CollectionConstantNode constants:
                    AscValidation.Require(constants.Collection.Count <= limits.MaximumODataInListItems, "limit_exceeded", "The in-list exceeds its bound.");
                    foreach (var constant in constants.Collection) Visit(constant, depth + 1); break;
                default: throw new AscException("unsupported_query", "The OData construct is not implemented by this profile.");
            }
        }
        if (Filter is not null) Visit(Filter, 0);
        static bool ScalarType(SingleValueNode node) => node.TypeReference?.IsPrimitive() == true
            && node.TypeReference.PrimitiveKind() is EdmPrimitiveTypeKind.String or EdmPrimitiveTypeKind.Decimal or EdmPrimitiveTypeKind.Boolean
                or EdmPrimitiveTypeKind.Int32 or EdmPrimitiveTypeKind.Int64 or EdmPrimitiveTypeKind.Guid or EdmPrimitiveTypeKind.Date
                or EdmPrimitiveTypeKind.DateTimeOffset;
        foreach (var sort in Sort) { Visit(sort.Expression, 0); _ = Path(sort.Expression); AscValidation.Require(ScalarType(sort.Expression), "unsupported_query", "Sorting requires a declared scalar field."); }
        foreach (var group in GroupBy) { Visit(group.Expression, 0); _ = Path(group.Expression); AscValidation.Require(ScalarType(group.Expression), "unsupported_query", "Grouping requires a declared scalar field."); }
        foreach (var aggregate in Aggregates)
            if (aggregate.Method != nameof(AggregationMethod.VirtualPropertyCount))
            {
                Visit(aggregate.Expression, 0); _ = Path(aggregate.Expression);
                AscValidation.Require(ScalarType(aggregate.Expression) && aggregate.Expression.TypeReference.PrimitiveKind() != EdmPrimitiveTypeKind.Guid
                    && (aggregate.Method != nameof(AggregationMethod.Sum)
                    || aggregate.Expression.TypeReference.PrimitiveKind() is EdmPrimitiveTypeKind.Decimal or EdmPrimitiveTypeKind.Int32 or EdmPrimitiveTypeKind.Int64), "unsupported_query", "Aggregates require a declared scalar; sum requires a number.");
            }
        AscValidation.Require(!GroupBy.Any(g => Aggregates.Any(a => a.Alias == g.Path[0])), "invalid_query", "Aggregate aliases must not collide with group roots.");
        AscValidation.Require(GroupBy.Select(g => string.Join('/', g.Path)).Concat(Aggregates.Select(a => a.Alias)).Distinct(StringComparer.Ordinal).Count()
            == GroupBy.Count + Aggregates.Count, "invalid_query", "Group and aggregate names collide.");
    }

    public static string[] Path(QueryNode node) => node switch
    {
        ConvertNode convert => Path(convert.Source),
        SingleValuePropertyAccessNode p => Path(p.Source).Append(p.Property.Name).ToArray(),
        SingleValueOpenPropertyAccessNode p => Path(p.Source).Append(p.Name).ToArray(),
        SingleComplexNode p => Path(p.Source).Append(p.Property.Name).ToArray(),
        CollectionPropertyAccessNode p => Path(p.Source).Append(p.Property.Name).ToArray(),
        CollectionComplexNode p => Path(p.Source).Append(p.Property.Name).ToArray(),
        ResourceRangeVariableReferenceNode or NonResourceRangeVariableReferenceNode => [],
        _ => throw new AscException("unsupported_query", "An explicit property path is required.")
    };

    public static object? Evaluate(QueryNode node, JsonElement document)
    {
        object? Eval(QueryNode child) => Evaluate(child, document);
        switch (node)
        {
            case ConstantNode value: return Number(value.Value);
            case ConvertNode convert: return Coerce(Eval(convert.Source), convert.TypeReference.PrimitiveKind());
            case ResourceRangeVariableReferenceNode: case NonResourceRangeVariableReferenceNode: return Scalar(document);
            case SingleValuePropertyAccessNode property: return Property(Eval(property.Source), property.Property.Name);
            case SingleValueOpenPropertyAccessNode property: return Property(Eval(property.Source), property.Name);
            case SingleComplexNode property: return Property(Eval(property.Source), property.Property.Name);
            case CollectionPropertyAccessNode property: return Property(Eval(property.Source), property.Property.Name);
            case CollectionComplexNode property: return Property(Eval(property.Source), property.Property.Name);
            case UnaryOperatorNode unary: return Eval(unary.Operand) is bool flag ? !flag : null;
            case BinaryOperatorNode binary:
                var left = Eval(binary.Left); var right = Eval(binary.Right);
                var hint = binary.Left.TypeReference?.PrimitiveKind() ?? binary.Right.TypeReference?.PrimitiveKind() ?? EdmPrimitiveTypeKind.None;
                if (hint != EdmPrimitiveTypeKind.None) { left = Coerce(left, hint); right = Coerce(right, hint); }
                if (binary.OperatorKind == BinaryOperatorKind.And)
                    return left is false || right is false ? false : left is true && right is true ? true : null;
                if (binary.OperatorKind == BinaryOperatorKind.Or)
                    return left is true || right is true ? true : left is false && right is false ? false : null;
                if (binary.OperatorKind is BinaryOperatorKind.Equal or BinaryOperatorKind.NotEqual)
                {
                    var equal = left is null || right is null ? left is null && right is null : Compare(left, right) == 0;
                    return binary.OperatorKind == BinaryOperatorKind.Equal ? equal : !equal;
                }
                if (left is null || right is null) return left is null && right is null
                    && binary.OperatorKind is BinaryOperatorKind.GreaterThanOrEqual or BinaryOperatorKind.LessThanOrEqual;
                var comparison = Compare(left, right);
                return binary.OperatorKind switch
                {
                    BinaryOperatorKind.GreaterThan => comparison > 0,
                    BinaryOperatorKind.GreaterThanOrEqual => comparison >= 0,
                    BinaryOperatorKind.LessThan => comparison < 0,
                    BinaryOperatorKind.LessThanOrEqual => comparison <= 0,
                    _ => throw new AscException("unsupported_query", "Unsupported comparison.")
                };
            case AnyNode any:
                return Array(Eval(any.Source)).Any(item => Evaluate(any.Body, item) is true);
            case AllNode all:
                return Array(Eval(all.Source)).All(item => Evaluate(all.Body, item) is true);
            case InNode inside:
                return ((CollectionConstantNode)inside.Right).Collection.Any(item => Equals(Eval(inside.Left), Eval(item)));
            case SingleValueFunctionCallNode function:
                var args = function.Parameters.Select(Eval).ToArray();
                if (args[0] is not string text || args[1] is not string part) return null;
                return function.Name switch
                {
                    "contains" => text.Contains(part, StringComparison.Ordinal),
                    "startswith" => text.StartsWith(part, StringComparison.Ordinal),
                    "endswith" => text.EndsWith(part, StringComparison.Ordinal),
                    _ => throw new AscException("unsupported_query", "Unsupported function.")
                };
            default: throw new AscException("unsupported_query", "Unsupported evaluation.");
        }
    }
    private static IEnumerable<JsonElement> Array(object? value) => value is JsonElement { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray() : [];
    private static object? Property(object? source, string name) => source is JsonElement { ValueKind: JsonValueKind.Object } obj
        && obj.TryGetProperty(name, out var value) ? Scalar(value) : null;
    public static object? Scalar(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetDecimal(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => value
    };
    private static object? Coerce(object? value, EdmPrimitiveTypeKind kind) => kind switch
    {
        EdmPrimitiveTypeKind.String => value is string ? value : null,
        EdmPrimitiveTypeKind.Decimal or EdmPrimitiveTypeKind.Int32 or EdmPrimitiveTypeKind.Int64 or EdmPrimitiveTypeKind.Double => value is decimal ? value : null,
        EdmPrimitiveTypeKind.Boolean => value is bool ? value : null,
        _ => value
    };
    private static object? Number(object? value) => value is int or long or double or float ? Convert.ToDecimal(value, CultureInfo.InvariantCulture) : value;
    public static int Compare(object? left, object? right)
    {
        if (left is null) return right is null ? 0 : -1;
        if (right is null) return 1;
        if (left is decimal a && right is decimal b) return a.CompareTo(b);
        if (left is bool first && right is bool second) return first.CompareTo(second);
        if (left is string x && right is string y)
            return x.EnumerateRunes().Select(r => r.Value).ToArray().AsSpan().SequenceCompareTo(y.EnumerateRunes().Select(r => r.Value).ToArray());
        throw new AscException("type_mismatch", "Values are not comparable in this profile.");
    }
    public int CompareDocuments(AscDocument a, AscDocument b)
    {
        foreach (var sort in Sort)
        {
            var result = Compare(Evaluate(sort.Expression, a.Value), Evaluate(sort.Expression, b.Value));
            if (result != 0) return sort.Descending ? -result : result;
        }
        return string.CompareOrdinal(a.Id, b.Id);
    }
    public AscDocument Project(AscDocument document)
    {
        if (Select.Count == 0) return document;
        var projected = new JsonObject();
        foreach (var path in Select)
        {
            var value = document.Value; var found = true;
            foreach (var segment in path)
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value)) { found = false; break; }
            if (found) Set(projected, path, JsonNode.Parse(value.GetRawText()));
        }
        return document with { Value = JsonSerializer.SerializeToElement(projected) };
    }
    public static void Set(JsonObject target, IReadOnlyList<string> path, JsonNode? value)
    {
        for (var i = 0; i < path.Count - 1; i++)
        {
            if (target[path[i]] is not JsonObject nested) { nested = new(); target[path[i]] = nested; }
            target = nested;
        }
        target[path[^1]] = value;
    }
}
