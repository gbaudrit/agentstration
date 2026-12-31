using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Models;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal static class BootstrapInfrastructureInputs
{
    internal static IReadOnlyList<BootstrapInfrastructureModelInput>? Read(
        BootstrapInfrastructureChoice? choice, IReadOnlyList<BootstrapResourceSource> documents)
    {
        if (choice is null) return null;
        var exclusive = choice.Variants.SelectMany(variant => variant.ResourceFiles).ToHashSet(StringComparer.Ordinal);
        var inputs = new List<BootstrapInfrastructureModelInput>();
        foreach (var variant in choice.Variants)
        {
            var active = variant.ResourceFiles.ToHashSet(StringComparer.Ordinal);
            foreach (var role in variant.ModelRoles)
            {
                var matching = documents.Where(document => (document.ResourceFile is not { } path || !exclusive.Contains(path) || active.Contains(path))
                    && document.Resource.Kind == ModelResourceKinds.ModelProfile
                    && document.Resource.Metadata.Name == role.ModelProfile.Name
                    && document.Resource.Metadata.Namespace == (role.ModelProfile.Namespace ?? ResourceNamespace.Default)).Take(2).ToArray();
                if (matching is [var match] && ReadInput(variant.Name, role.Role, match.Resource.Definition, match.Resource.Metadata.Namespace) is { } input)
                    inputs.Add(input);
            }
        }
        return inputs;
    }

    private static BootstrapInfrastructureModelInput? ReadInput(string variant, BootstrapModelRole role,
        JsonElement definition, ResourceNamespace ownerNamespace)
    {
        var provider = Property(definition, "provider");
        var providerName = Text(provider, "name");
        var scope = Text(provider, "scopeRef");
        if (string.IsNullOrWhiteSpace(providerName) || scope is not null && scope != ResourceScopeRef.Instance.Value)
            return null;
        ResourceNamespace providerNamespace;
        try { providerNamespace = Text(provider, "namespace") is { } ns ? new(ns) : ownerNamespace; }
        catch (ArgumentException) { return null; }

        var modelName = Property(Property(definition, "model"), "name");
        var format = Text(Property(definition, "output"), "format");
        var reference = new ResourceReference(providerName, ResourceScopeRef.Instance, providerNamespace);
        if (modelName.ValueKind == JsonValueKind.String && modelName.GetString() is { Length: > 0 } fixedModel)
            return new(variant, role, reference, null, fixedModel, null, format);
        var configured = Property(modelName, "valueFrom");
        if (Text(configured, "type") != "string" || Text(configured, "configuration") is not { Length: > 0 } configuration)
            return null;
        return new(variant, role, reference, configuration, null, Text(configured, "default"), format);
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;
}
