using Agentstration.Functions.Contracts;
using Agentstration.Schemas;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
namespace Agentstration.Functions.Builtins;

public static class BuiltinFunctionServiceCollectionExtensions
{
    public static IServiceCollection AddBuiltinTransformationFunctions(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INativeTransformationFunction, JsonSelectFunction>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INativeTransformationFunction, XmlToJsonFunction>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INativeTransformationFunction, JsonProjectContentFunction>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INativeTransformationFunction, CollectionFilterFunction>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INativeTransformationFunction, CollectionDistinctFunction>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INativeTransformationFunction, ArtifactExplodeFunction>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<INativeTransformationFunction, JsonExplodeFunction>());

        services.TryAddEnumerable(ServiceDescriptor.Singleton<ISchemaFormatHandler, TransformationSchemaFormatHandler>());
        foreach (var (id, description) in Descriptions)
            if (!services.Any(value => value.ServiceType == typeof(NativeFunctionCatalogEntry) && value.ImplementationInstance is NativeFunctionCatalogEntry entry && entry.ImplementationId == id))
                services.AddSingleton(new NativeFunctionCatalogEntry(id, description));
        return services;
    }
    internal static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["xml.to_json"] = "Convert bounded XML using explicit child/attribute paths and namespace mappings. Expose a published transformation Schema to validate exact XSD input and JSON output contracts.",
        ["json.select"] = "Select a JSON value at a JSON Pointer path. Returns the selected object, array or scalar as one value. An empty path selects the root; a missing path fails.",
        ["json.explode"] = "Select a non-empty array of JSON objects as records of one logical Artifact. path selects the data; itemSchema selects an exact record contract, including a published sub-schema. Document Storage stores separate rows; builtin local Storage stores separate JSON files. At most 100 records and 64 KiB of JSON per Artifact. Existing artifact.explode creates independent Artifacts instead.",
        ["json.project"] = "Keep selected property paths on an object or on every item of a collection, preserving nested objects, optional absence and item order. Explicit name/path mappings are also supported. Record collections retain their projected contract. Use either paths or properties, not both. target defaults to value; choose contents explicitly for governed Artifact contents.",
        ["collection.filter"] = "Keep array elements whose value at the JSON Pointer path equals the supplied JSON value. Preserves input order. An empty path compares whole elements; a missing path fails.",
        ["collection.distinct"] = "Remove duplicate array elements using the value at the JSON Pointer path as their key. Keeps the first occurrence and preserves input order. An empty path compares whole elements.",
        ["artifact.explode"] = "Read JSON Artifact contents and prepare one publishable Artifact per array element or object value at a JSON Pointer path. Expects an Artifact manifest or an object with a content property. arrayItems preserves array order; objectValues sorts property names. concatenateArrays joins an array of arrays in order into a single publishable Artifact. Storage happens later in the publication pipeline. itemSchema validates each child; maximumOutputs defaults to 100."
    };
}
