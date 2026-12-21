using System.Text.Json.Nodes;
using Microsoft.OData.Edm;

namespace Agentstration.Asc.OData;

public static class ODataRecordSchema
{
    public static JsonObject ObjectSchema(IEdmStructuredType type)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var property in type.StructuralProperties())
        {
            properties[property.Name] = PropertySchema(property.Type);
            if (!property.Type.IsNullable && !property.Type.IsCollection()) required.Add(property.Name);
        }
        return new() { ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false };
    }

    public static JsonObject PropertySchema(IEdmTypeReference type)
    {
        JsonObject schema;
        if (type.IsCollection()) return new() { ["type"] = "array", ["items"] = PropertySchema(type.AsCollection().ElementType()) };
        if (type.Definition is IEdmStructuredType structure) schema = ObjectSchema(structure);
        else
        {
            var (name, format) = type.PrimitiveKind() switch
            {
                EdmPrimitiveTypeKind.Boolean => ("boolean", (string?)null),
                EdmPrimitiveTypeKind.Int32 or EdmPrimitiveTypeKind.Int64 => ("integer", null),
                EdmPrimitiveTypeKind.Decimal => ("number", null),
                EdmPrimitiveTypeKind.Guid => ("string", "uuid"),
                EdmPrimitiveTypeKind.Date => ("string", "date"),
                EdmPrimitiveTypeKind.DateTimeOffset => ("string", "date-time"),
                _ => ("string", null)
            };
            schema = new() { ["type"] = name };
            if (format is not null) schema["format"] = format;
        }
        if (type.IsNullable) schema["type"] = new JsonArray(schema["type"]!.DeepClone(), JsonValue.Create("null"));
        return schema;
    }

}
