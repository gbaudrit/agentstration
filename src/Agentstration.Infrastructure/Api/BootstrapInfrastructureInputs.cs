using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Models;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

internal static class BootstrapInfrastructureInputs
{
    internal static IReadOnlyList<BootstrapInfrastructureModelInput>? Read(
        BootstrapInfrastructureChoice? choice, IReadOnlyList<BootstrapResourceSource> documents,
        IReadOnlyList<BootstrapProfileBinding> bindings)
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
                if (matching is [var match] && ReadInput(variant.Name, role.Role, match.Resource.Definition, match.Resource.Metadata.Namespace, bindings) is { } input)
                    inputs.Add(input);
            }
        }
        return inputs;
    }

    private static BootstrapInfrastructureModelInput? ReadInput(string variant, BootstrapModelRole role,
        JsonElement definition, ResourceNamespace ownerNamespace, IReadOnlyList<BootstrapProfileBinding> bindings)
    {
        var provider = Property(definition, "provider");
        string? binding = Binding(definition);
        ResourceReference? reference = null;
        if (binding is not null)
        {
            if (!bindings.Any(item => item.Name == binding && item.TargetKind == BootstrapBindingTargetKind.ModelProvider
                && item.ExtensionTarget is null)) return null;
        }
        else
        {
            var providerName = Text(provider, "name");
            var scope = Text(provider, "scopeRef");
            if (string.IsNullOrWhiteSpace(providerName) || scope is not null && scope != ResourceScopeRef.Instance.Value)
                return null;
            try { reference = new(providerName, ResourceScopeRef.Instance, Text(provider, "namespace") is { } ns ? new(ns) : ownerNamespace); }
            catch (ArgumentException) { return null; }
        }

        var modelName = Property(Property(definition, "model"), "name");
        if (modelName.ValueKind == JsonValueKind.String && modelName.GetString() is { Length: > 0 } fixedModel)
            return new(variant, role, reference, null, fixedModel, null, OutputFormat: null) { ProviderBinding = binding };
        var configured = Property(modelName, "valueFrom");
        if (Text(configured, "type") != "string" || Text(configured, "configuration") is not { Length: > 0 } configuration)
            return null;
        return new(variant, role, reference, configuration, null, Text(configured, "default"), OutputFormat: null) { ProviderBinding = binding };
    }

    internal static string? Binding(JsonElement definition)
    {
        var provider = Property(definition, "provider");
        return provider.ValueKind == JsonValueKind.Object && provider.EnumerateObject().Count() == 1 ? Text(provider, "binding") : null;
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;

    private static string? Text(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;
}
