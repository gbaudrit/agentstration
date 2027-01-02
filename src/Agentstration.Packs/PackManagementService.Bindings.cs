using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Knowledge.Contracts;
using Agentstration.Models;
using Agentstration.Parameters;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Secrets;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;

namespace Agentstration.Packs;

public sealed partial class PackManagementService
{
    public async Task<IReadOnlyList<PackResourceDocument>> BindLegacyProfileAsync(PackArchive archive,
        IReadOnlyList<PackBindingSelection> requestedBindings, CancellationToken cancellationToken)
    {
        if (archive.ProfileIndex is not null)
            throw new PackValidationException("pack_profile_binding_invalid", "Choose exact profile bindings for an indexed archive.");
        var metadata = archive.Manifest.Metadata;
        var bindings = await PrepareBindingsAsync(archive, new(metadata.Publisher, metadata.Name), requestedBindings, cancellationToken);
        if (bindings.Any(binding => (binding.Required || requestedBindings.Any(selection => selection.Name == binding.Name))
            && !binding.TargetAvailable))
            throw new PackValidationException("pack_binding_unresolved", "A legacy Pack binding is missing or unavailable.");
        var targets = bindings.ToDictionary(binding => binding.Name,
            binding => binding.TargetAvailable ? binding.Target : null, StringComparer.Ordinal);
        return archive.Resources.Select(resource => ResolveBindings(resource, targets)).ToArray();
    }

    private async Task<IReadOnlyList<PackBindingPreview>> PrepareBindingsAsync(
        PackArchive archive,
        PackIdentity identity,
        IReadOnlyList<PackBindingSelection> requestedBindings,
        CancellationToken cancellationToken)
    {
        var duplicates = requestedBindings.GroupBy(binding => binding.Name, StringComparer.Ordinal).FirstOrDefault(group => group.Count() > 1);
        if (duplicates is not null)
            throw new PackValidationException("pack_binding_selection_duplicate", $"Pack binding '{duplicates.Key}' was selected more than once.");
        var declaredNames = archive.Manifest.Definition.Bindings.Select(binding => binding.Name).ToHashSet(StringComparer.Ordinal);
        var unknownSelection = requestedBindings.FirstOrDefault(binding => !declaredNames.Contains(binding.Name));
        if (unknownSelection is not null)
            throw new PackValidationException("pack_binding_selection_unknown", $"Pack binding '{unknownSelection.Name}' is not declared by this Pack.");

        var stored = await GetConfigurationAsync(identity, cancellationToken);
        var targets = stored?.Value.Definition.Bindings
            .Where(saved => archive.Manifest.Definition.Bindings.Any(binding => binding.Name == saved.Name && binding.TargetKind == saved.TargetKind))
            .ToDictionary(binding => binding.Name, binding => binding.Target, StringComparer.Ordinal)
            ?? new Dictionary<string, ResourceReference>(StringComparer.Ordinal);
        foreach (var selection in requestedBindings)
        {
            targets[selection.Name] = Normalize(selection.Target);
        }

        var result = new List<PackBindingPreview>(archive.Manifest.Definition.Bindings.Count);
        foreach (var requirement in archive.Manifest.Definition.Bindings)
        {
            var uses = archive.Resources
                .Where(resource => BindingNames(resource).Contains(requirement.Name, StringComparer.Ordinal))
                .Select(resource => new PackBindingUsage(resource.Kind, resource.Name, resource.Path))
                .ToArray();
            targets.TryGetValue(requirement.Name, out var target);
            var available = target is not null && await BindingTargetExistsAsync(requirement.TargetKind, target, cancellationToken);
            result.Add(new(
                requirement.Name,
                requirement.TargetKind,
                requirement.DisplayName ?? requirement.Name,
                requirement.Description,
                requirement.Required,
                uses,
                target,
                available));
        }
        return result;
    }

    private async Task<bool> BindingTargetExistsAsync(PackBindingTargetKind kind, ResourceReference target, CancellationToken cancellationToken)
    {
        var @namespace = target.Namespace ?? ResourceNamespace.Default;
        return kind switch
        {
            PackBindingTargetKind.ModelProfile => await store.GetAsync<ModelProfileResource>(new(ModelResourceKinds.ModelProfile, target.Name, @namespace), cancellationToken) is not null,
            PackBindingTargetKind.ModelProvider => await store.GetAsync<ModelProviderResource>(new(ModelResourceKinds.ModelProvider, target.Name, @namespace), cancellationToken) is not null,
            PackBindingTargetKind.RuntimeProfile => await store.GetAsync<RuntimeProfileResource>(new(RuntimeProfileResourceKinds.RuntimeProfile, target.Name, @namespace), cancellationToken) is not null,
            PackBindingTargetKind.ExtensionRegistration => await store.GetAsync<ExtensionRegistrationResource>(new(ExtensionKinds.ExtensionRegistration, target.Name, @namespace), cancellationToken) is not null,
            PackBindingTargetKind.Parameter => target.ScopeRef is { } parameterScope
                && await store.GetExactAsync<ParameterResource>(ScopedResourceAddress.Create(parameterScope, @namespace,
                    ParameterResourceKinds.Parameter, target.Name), cancellationToken) is not null,
            PackBindingTargetKind.Secret => await store.GetAsync<SecretResource>(new(SecretResourceKinds.Secret, target.Name, @namespace), cancellationToken) is not null,
            PackBindingTargetKind.Storage => target.ScopeRef is { } storageScope
                && await store.GetExactAsync<StorageResource>(new(storageScope, @namespace, StorageResourceKinds.Storage, target.Name), cancellationToken) is not null,
            PackBindingTargetKind.DataSource => target.ScopeRef is { } sourceScope
                && await store.GetExactAsync<DataSourceResource>(new(sourceScope, @namespace, DataSourceResourceKinds.DataSource, target.Name), cancellationToken) is not null,
            PackBindingTargetKind.KnowledgeBinding => target.ScopeRef is { } knowledgeScope
                && await store.GetExactAsync<KnowledgeBindingResource>(new(knowledgeScope, @namespace, KnowledgeKinds.Binding, target.Name), cancellationToken) is not null,
            PackBindingTargetKind.StoreProfile => target.ScopeRef is { } profileScope
                && await store.GetExactAsync<StoreProfileDefinitionResource>(new(profileScope, @namespace, StoreProfileKinds.Definition, target.Name), cancellationToken) is not null,
            _ => false
        };
    }

    private Task<StoredResource<PackConfigurationResource>?> GetConfigurationAsync(PackIdentity identity, CancellationToken cancellationToken) =>
        store.GetAsync<PackConfigurationResource>(new(PackKinds.PackConfiguration, identity.ResourceName), cancellationToken);

    private async Task SaveConfigurationAsync(PackIdentity identity, IReadOnlyList<PackBindingResolution> bindings, CancellationToken cancellationToken)
    {
        var current = await GetConfigurationAsync(identity, cancellationToken);
        var resource = new PackConfigurationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackKinds.PackConfiguration,
            Metadata = new ResourceMetadata { Name = identity.ResourceName },
            Generation = current is null ? 1 : checked(current.Value.Generation + 1),
            Status = new ResourceStatus { ProvisioningState = ProvisioningState.Succeeded },
            Definition = new PackConfigurationProperties
            {
                Publisher = identity.Publisher,
                PackName = identity.Name,
                Bindings = bindings,
                UpdatedAt = timeProvider.GetUtcNow()
            }
        };
        _ = await store.PutAsync(resource, current?.ETag, current is null, cancellationToken);
    }

    private static ResourceReference Normalize(ResourceReference target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target.Name);
        return new(target.Name.Trim(), target.ScopeRef, target.Namespace ?? ResourceNamespace.Default);
    }

    private static PackResourceDocument ResolveBindings(PackResourceDocument resource, IReadOnlyDictionary<string, ResourceReference?> targets)
    {
        var node = JsonNode.Parse(resource.Manifest.GetRawText())
            ?? throw new PackValidationException("pack_resource_invalid", $"Resource '{resource.Path}' is empty.");
        var resolved = ResolveNode(node, targets, resource.Kind == FlowResourceKinds.Flow);
        return resource with { Manifest = JsonSerializer.SerializeToElement(resolved) };
    }

    // Flow metadata and definition.metadata are string maps. A key named "binding" is literal
    // there, even when its value matches a declared placeholder in the graph.
    private static JsonNode? ResolveNode(JsonNode? node, IReadOnlyDictionary<string, ResourceReference?> targets,
        bool skipFlowMetadata = false)
    {
        if (node is JsonObject bindingObject
            && bindingObject.Count is 1 or 2
            && bindingObject["binding"] is JsonValue bindingValue
            && bindingValue.TryGetValue<string>(out var bindingName))
        {
            if (!targets.TryGetValue(bindingName, out var target))
                throw new PackValidationException("pack_binding_reference_unknown", $"Resource references undeclared Pack binding '{bindingName}'.");
            if (target is null) return null;
            if (bindingObject.Count == 2)
            {
                if (bindingObject["referenceKind"] is not JsonValue kindValue
                    || !kindValue.TryGetValue<string>(out var referenceKind))
                    throw new PackValidationException("pack_binding_reference_invalid", $"Pack binding '{bindingName}' has an invalid exact reference kind.");
                var resourceKind = referenceKind switch
                {
                    "parameter" => ParameterResourceKinds.Parameter,
                    "secret" => SecretResourceKinds.Secret,
                    _ => throw new PackValidationException("pack_binding_reference_invalid", $"Pack binding '{bindingName}' has unsupported exact reference kind '{referenceKind}'.")
                };
                if (target.ScopeRef is not { } scopeRef || scopeRef == default)
                    throw new PackValidationException("pack_binding_scope_required", $"Pack binding '{bindingName}' requires an exact scoped target.");
                return new JsonObject
                {
                    ["address"] = new JsonObject
                    {
                        ["namespace"] = (target.Namespace ?? ResourceNamespace.Default).Value,
                        ["kind"] = resourceKind,
                        ["name"] = target.Name
                    },
                    ["scopeRef"] = scopeRef.Value
                };
            }
            return new JsonObject
            {
                ["name"] = target.Name,
                ["namespace"] = (target.Namespace ?? ResourceNamespace.Default).Value,
                ["scopeRef"] = target.ScopeRef?.Value
            };
        }
        if (node is JsonObject objectNode)
        {
            foreach (var property in objectNode.ToArray())
            {
                if (skipFlowMetadata && property.Key == "metadata") continue;
                var resolved = ResolveNode(property.Value, targets, skipFlowMetadata && property.Key == "definition");
                if (!ReferenceEquals(resolved, property.Value)) objectNode[property.Key] = resolved;
            }
        }
        else if (node is JsonArray arrayNode)
        {
            for (var index = 0; index < arrayNode.Count; index++)
            {
                var resolved = ResolveNode(arrayNode[index], targets);
                if (!ReferenceEquals(resolved, arrayNode[index])) arrayNode[index] = resolved;
            }
        }
        return node;
    }

    private static IReadOnlyList<string> BindingNames(PackResourceDocument resource)
    {
        var names = new List<string>();
        Visit(resource.Manifest, names, resource.Kind == FlowResourceKinds.Flow);
        return names;
    }

    private static void Visit(JsonElement element, List<string> names, bool skipFlowMetadata = false)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var properties = element.EnumerateObject().ToArray();
            var binding = properties.SingleOrDefault(property => property.NameEquals("binding"));
            if (properties.Length is 1 or 2
                && binding.Value.ValueKind == JsonValueKind.String
                && (properties.Length == 1 || properties.Any(property => property.NameEquals("referenceKind"))))
            {
                names.Add(binding.Value.GetString()!);
                return;
            }
            foreach (var property in properties)
            {
                if (skipFlowMetadata && property.NameEquals("metadata")) continue;
                Visit(property.Value, names, skipFlowMetadata && property.NameEquals("definition"));
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray()) Visit(item, names);
        }
    }
}

