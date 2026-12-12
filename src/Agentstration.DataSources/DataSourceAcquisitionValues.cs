using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Tools;

namespace Agentstration.DataSources;

/// <summary>Prepares saved operation inputs without materializing Secrets across durable boundaries.</summary>
public sealed class DataSourceAcquisitionValues(IResourceStore store, IParameterResolver parameters,
    ISecretAccessAuthorizer secrets, IRequestContextScopeFactory requestScopes)
{
    public async Task<IReadOnlyList<DataSourceParameterBinding>> PinAsync(DataSourceResource source, CancellationToken token)
    {
        var result = new List<DataSourceParameterBinding>();
        foreach (var binding in Bindings(source))
        {
            var address = Address(binding);
            try
            {
                if (binding.Parameter is { } parameter)
                {
                    if (await parameters.ResolveAsync(parameter, new(source.ScopeRef!.Value, source.Address), token) is null) throw Invalid();
                }
                else if (binding.Secret is { } secret
                    && await secrets.GetAuthorizedStatusAsync(secret, new(source.ScopeRef!.Value, source.Address), token) != SecretValueStatus.Configured)
                    throw Invalid();
            }
            catch (Exception exception) when (exception is ParameterAccessDeniedException or SecretResolutionException
                or ResourceScopeAccessDeniedException or ResourceReferenceOutsideScopeException)
            { throw Invalid(); }
            var identity = await IdentityAsync(address, token);
            if (binding.ResourceUid is { } expected && expected != identity) throw Invalid();
            result.Add(binding with { ResourceUid = identity });
        }
        return result;
    }

    public async Task<(JsonElement Parameters, IReadOnlyList<SecretInputReference> Secrets)> PrepareAsync(
        DataSourceResource source, JsonElement schema, CancellationToken token, JsonElement? acceptedParameters = null)
    {
        var acquisition = source.Definition.Dataset!.Acquisition;
        var bindings = Bindings(source);
        if (bindings.Count == 0) return (acquisition.Parameters.Clone(), []);
        if (acquisition.Parameters.ValueKind != JsonValueKind.Object || schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Object) throw Invalid();
        ValidateObjectNames(acquisition.Parameters);
        var values = JsonNode.Parse(acquisition.Parameters.GetRawText())!.AsObject();
        var references = new List<SecretInputReference>();
        try
        {
            foreach (var binding in bindings)
            {
                var path = Path(binding);
                var input = InputSchema(schema, path);
                var address = Address(binding);
                if (binding.ResourceUid is not { } uid || uid != await IdentityAsync(address, token)) throw Invalid();
                if (binding.Parameter is { } parameter)
                {
                    var resolved = await parameters.ResolveAsync(parameter, new(source.ScopeRef!.Value, source.Address), token)
                        ?? throw Invalid();
                    SetValue(values, path, acceptedParameters is { } accepted && TryValue(accepted, path, out var pinned)
                        ? pinned : resolved.Value);
                }
                else
                {
                    if (!input.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "string"
                        || await secrets.GetAuthorizedStatusAsync(binding.Secret!, new(source.ScopeRef!.Value, source.Address), token)
                            != SecretValueStatus.Configured) throw Invalid();
                    var identity = path.Count == 1 ? $"datasource:{source.Uid:D}:{binding.Name}:{uid:D}"
                        : $"datasource-nested:{source.Uid:D}:{JsonSerializer.Serialize(path)}:{uid:D}";
                    var id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
                    references.Add(new(id, binding.Secret!, uid, new(source.ScopeRef.Value, source.Address)));
                    SetValue(values, path, SecretInputs.Marker(id));
                }
            }
            if (SecretInputs.ContainsReference(acquisition.Parameters, references)) throw Invalid();
            var prepared = JsonSerializer.SerializeToElement(values);
            ToolInputSchemaValidator.Validate(schema, prepared, references);
            return (prepared, references);
        }
        catch (Exception exception) when (exception is ParameterAccessDeniedException or SecretResolutionException
            or ResourceScopeAccessDeniedException or ResourceReferenceOutsideScopeException or ToolInputValidationException)
        { throw Invalid(); }
    }

    private static IReadOnlyList<DataSourceParameterBinding> Bindings(DataSourceResource source)
    {
        var bindings = source.Definition.Dataset!.Acquisition.ParameterBindings;
        if (bindings.Count > 64 || bindings.Any(b => b.PropertyPath?.Count > 16
            || Path(b).Any(segment => string.IsNullOrWhiteSpace(segment) || segment.Length > 128))) throw Invalid();
        var paths = bindings.Select(Path).ToArray();
        for (var index = 0; index < paths.Length; index++)
            for (var other = index + 1; other < paths.Length; other++)
                if (paths[index].Take(Math.Min(paths[index].Count, paths[other].Count))
                    .SequenceEqual(paths[other].Take(Math.Min(paths[index].Count, paths[other].Count)), StringComparer.Ordinal)) throw Invalid();
        return bindings;
    }

    private static IReadOnlyList<string> Path(DataSourceParameterBinding binding) => [binding.Name, .. binding.PropertyPath ?? []];

    private static JsonElement InputSchema(JsonElement schema, IReadOnlyList<string> path)
    {
        foreach (var segment in path)
        {
            if (schema.ValueKind != JsonValueKind.Object || !schema.TryGetProperty("properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object || !properties.TryGetProperty(segment, out schema)) throw Invalid();
        }
        return schema;
    }

    private static bool TryValue(JsonElement value, IReadOnlyList<string> path, out JsonElement result)
    {
        foreach (var segment in path)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segment, out value))
            { result = default; return false; }
        }
        result = value;
        return true;
    }

    private static void ValidateObjectNames(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw Invalid();
                ValidateObjectNames(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) ValidateObjectNames(item);
    }

    private static void SetValue(JsonObject values, IReadOnlyList<string> path, JsonElement value)
    {
        for (var index = 0; index < path.Count - 1; index++)
        {
            if (!values.TryGetPropertyValue(path[index], out var child))
                values[path[index]] = child = new JsonObject();
            if (child is not JsonObject nested) throw Invalid();
            values = nested;
        }
        if (values.ContainsKey(path[^1])) throw Invalid();
        values[path[^1]] = JsonNode.Parse(value.GetRawText());
    }

    private static ScopedResourceAddress Address(DataSourceParameterBinding binding)
    {
        if (binding.Parameter is { } parameter && binding.Secret is null && parameter.Address.Kind == ParameterResourceKinds.Parameter)
            return new(parameter.ScopeRef, parameter.Address.Namespace, parameter.Address.Kind, parameter.Address.Name);
        if (binding.Secret is { ScopeRef: { } scope } secret && binding.Parameter is null && secret.Address.Kind == "Secret")
            return new(scope, secret.Address.Namespace, secret.Address.Kind, secret.Address.Name);
        throw Invalid();
    }

    private async Task<Guid> IdentityAsync(ScopedResourceAddress address, CancellationToken token)
    {
        // Value authorization stays in the caller context; only identity metadata uses the owner inventory.
        using var system = requestScopes.PushSystem();
        for (var skip = 0; skip < 4096; skip += 128)
        {
            var page = await store.ListExactInventoryAsync(address.ScopeRef, skip, 128, token);
            var found = page.FirstOrDefault(r => r.Kind == address.Kind && r.Namespace == address.Namespace && r.Name == address.Name);
            if (found is not null) return found.Uid;
            if (page.Count < 128) break;
        }
        throw Invalid();
    }

    private static DataSourceValidationException Invalid() => new("data_source_parameter_binding_invalid",
        "An operation input binding is invalid, unavailable, replaced or unauthorized.");
}
