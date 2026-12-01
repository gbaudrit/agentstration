using System.Text.Json;
using System.Text.Json.Serialization;
namespace Agentstration.Functions.Contracts;
/// <summary>Common explicit engine/input/output references; rule semantics belong to the registered declaration format.</summary>
public static class NativeFunctionDeclarations
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public static TransformationSchemaDeclaration Parse(JsonElement value) => value.Deserialize<TransformationSchemaDeclaration>(Json) ?? throw new JsonException();
}
