using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Storage;

public sealed class StorageManifestDefinitionValidator : IResourceManifestBindingTemplateValidator
{
    public string Kind => StorageResourceKinds.Storage;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) => ValidateTemplate(definition, []);

    public IReadOnlyList<ResourceManifestDefinitionIssue> ValidateTemplate(
        JsonElement definition, IReadOnlyList<ResourceManifestBindingUse> bindings)
    {
        try
        {
            if (definition.ValueKind != JsonValueKind.Object)
                return Invalid("The manifest does not match the Storage definition schema.");
            var type = ResourceGraphNativeReference.Field(definition, "type");
            var service = ResourceGraphNativeReference.Field(definition, "connectedService");
            var portableType = ResourceGraphNativeReference.HasPortableSelector(type);
            var portableService = ResourceGraphNativeReference.HasPortableSelector(service);
            if (portableType && ResourceGraphNativeReference.ReadPortableType(type, StorageResourceKinds.StorageType) is null)
                return Invalid("The portable Storage type must pin an exact version, schema and contract.");
            if (portableService && ResourceGraphNativeReference.ReadPortableResource(service, ConnectedServiceResourceKinds.ConnectedService) is null)
                return Invalid("The portable Storage connection must name one exact Connected Service.");
            if (bindings.Count != 0)
            {
                if (bindings is not [var binding] || !IsConnection(binding) || portableService)
                    return Invalid("Storage accepts a single required Connected Service slot on connectedService.");
                portableService = true;
            }

            var checkedDefinition = JsonNode.Parse(definition.GetRawText())!.AsObject();
            if (portableType) checkedDefinition["type"] = null;
            if (portableService)
            {
                if (checkedDefinition["connectedServiceType"] is not null)
                    return Invalid("The Connected Service type is resolved from the portable connection.");
                checkedDefinition["connectedService"] = null;
                var mappings = ResourceGraphNativeReference.Field(definition, "bindings");
                if (mappings.ValueKind != JsonValueKind.Undefined && !ValidExportSelections(mappings))
                    return Invalid("Portable Storage bindings must map distinct requirements to named exports.");
                checkedDefinition.Remove("bindings");
            }
            var storage = ResourceManifestSerializer.FromJsonStrict<StorageProperties>(checkedDefinition.ToJsonString());
            StorageManagementService.ValidateDefinitionShape(storage, portableType);
            if (!portableService && storage.ConnectedService is null && (storage.ConnectedServiceType is not null || storage.Bindings.Count != 0)
                || storage.ConnectedService is not null && storage.ConnectedServiceType is null)
                return Invalid("Storage export bindings require an exact Connected Service and its type.");
            return [];
        }
        catch (JsonException)
        {
            return Invalid("The manifest does not match the Storage definition schema.");
        }
        catch (StorageException exception)
        {
            return [new(exception.Code, exception.Message)];
        }
    }

    public JsonElement WriteReference(ResourceManifestBindingUse binding, ResourceManifestBindingReference reference) =>
        IsConnection(binding) && reference.Kind == ConnectedServiceResourceKinds.ConnectedService && reference.Version is null
            ? JsonSerializer.SerializeToElement(new { resourceRef = new { reference.Name, reference.Namespace, reference.ScopeRef, reference.Kind } }, JsonSerializerOptions.Web)
            : default;

    private static bool IsConnection(ResourceManifestBindingUse binding) => binding.Path == "/connectedService"
        && binding.Slot is
        {
            Required: true, Kind: ResourceManifestBindingKind.Resource,
            TargetKind: ConnectedServiceResourceKinds.ConnectedService
        };

    private static bool ValidExportSelections(JsonElement mappings)
    {
        if (mappings.ValueKind != JsonValueKind.Array || mappings.GetArrayLength() > 64) return false;
        var requirements = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mapping in mappings.EnumerateArray())
        {
            if (mapping.ValueKind != JsonValueKind.Object || mapping.EnumerateObject().Count() != 2) return false;
            var requirement = ResourceGraphNativeReference.Text(mapping, "requirementId");
            var export = ResourceGraphNativeReference.Text(mapping, "exportName");
            StorageValidation.MemberId(requirement);
            StorageValidation.MemberId(export);
            if (!requirements.Add(requirement!)) return false;
        }
        return true;
    }

    private static IReadOnlyList<ResourceManifestDefinitionIssue> Invalid(string message) => [new("storage_definition_invalid", message)];
}
