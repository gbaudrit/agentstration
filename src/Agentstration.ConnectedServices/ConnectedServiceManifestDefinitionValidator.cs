using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Parameters;
using Agentstration.ResourceGraph.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Secrets;

namespace Agentstration.ConnectedServices;

public sealed class ConnectedServiceManifestDefinitionValidator : IResourceManifestBindingTemplateValidator
{
    public string Kind => ConnectedServiceResourceKinds.ConnectedService;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) => ValidateTemplate(definition, []);

    public IReadOnlyList<ResourceManifestDefinitionIssue> ValidateTemplate(
        JsonElement definition, IReadOnlyList<ResourceManifestBindingUse> bindings)
    {
        try
        {
            var placeholders = new Dictionary<int, ResourceManifestBindingUse>();
            var type = ResourceGraphNativeReference.Field(definition, "type");
            var portableType = ResourceGraphNativeReference.HasPortableSelector(type);
            if (portableType && ResourceGraphNativeReference.ReadPortableType(type, ConnectedServiceResourceKinds.ConnectedServiceType) is null)
                return Invalid("The portable Connected Service type must pin an exact version, schema and contract.");
            var document = definition.GetRawText();
            if (portableType)
            {
                var portable = JsonNode.Parse(document)!.AsObject();
                portable["type"] = null;
                document = portable.ToJsonString();
            }
            if (bindings.Count > 0)
            {
                var template = JsonNode.Parse(document) as JsonObject;
                if (template?["bindings"] is not JsonArray inputs)
                    return Invalid("Connected Service slots must bind native input fields.");
                foreach (var binding in bindings)
                {
                    var path = binding.Path.Split('/');
                    if (path.Length != 4 || path[1] != "bindings" || !binding.Slot.Required
                        || !int.TryParse(path[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                        || index >= inputs.Count || inputs[index] is not JsonObject input
                        || path[3] != FieldFor(binding.Slot) || !placeholders.TryAdd(index, binding)
                        || !input.Remove(path[3]))
                        return Invalid("A Connected Service slot must supply exactly one required input value of the matching kind.");
                }
                document = template.ToJsonString();
            }

            var service = ResourceManifestSerializer.FromJsonStrict<ConnectedServiceProperties>(document);
            ConnectedServiceManagementService.ValidateDefinitionShape(service, portableType);
            var inputIds = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < service.Bindings.Count; index++)
            {
                var input = service.Bindings[index];
                if (input is null || string.IsNullOrWhiteSpace(input.InputId) || !inputIds.Add(input.InputId))
                    return Invalid("Connected Service input IDs must be nonempty and unique.");
                if (!ValidInput(input, placeholders.GetValueOrDefault(index)))
                    return Invalid("A Connected Service input must have a single value matching its declared binding kind.");
            }
            return [];
        }
        catch (JsonException)
        {
            return Invalid("The manifest does not match the Connected Service definition schema.");
        }
        catch (ConnectedServiceValidationException exception)
        {
            return Invalid(exception.Message);
        }
    }

    public JsonElement WriteReference(ResourceManifestBindingUse binding, ResourceManifestBindingReference reference) =>
        binding.Slot.Kind == ResourceManifestBindingKind.Resource && reference.Kind == ParameterResourceKinds.Parameter
            ? JsonSerializer.SerializeToElement(new ParameterReference(reference.Address.Address, reference.ScopeRef), JsonSerializerOptions.Web)
            : default;

    private static bool ValidInput(ConnectedServiceValueBinding input, ResourceManifestBindingUse? placeholder)
    {
        var field = placeholder is null ? null : FieldFor(placeholder.Slot);
        if (field is not null)
        {
            if (input.Parameter is not null || input.Secret is not null || input.Literal is not null) return false;
            return input.Kind switch
            {
                ConnectedServiceBindingKind.Parameter => field == "parameter",
                ConnectedServiceBindingKind.Secret => field == "secret",
                ConnectedServiceBindingKind.Literal => field == "literal",
                _ => false
            };
        }

        return input.Kind switch
        {
            ConnectedServiceBindingKind.Parameter => input.Parameter is { ScopeRef: var scope }
                && scope != default && input.Parameter.Address.Kind == ParameterResourceKinds.Parameter
                && input.Secret is null && input.Literal is null,
            ConnectedServiceBindingKind.Secret => input.Secret is { ScopeRef: { } secretScope }
                && secretScope != default && input.Secret.Address.Kind == SecretResourceKinds.Secret
                && input.Parameter is null && input.Literal is null,
            ConnectedServiceBindingKind.Literal => input.Parameter is null && input.Secret is null
                && input.Literal is { ValueKind: JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False } literal
                && JsonSerializer.SerializeToUtf8Bytes(literal).Length <= ConnectedServiceManagementService.MaximumLiteralBytes,
            _ => false
        };
    }

    private static string? FieldFor(ResourceManifestBindingSlot slot) => slot.Kind switch
    {
        ResourceManifestBindingKind.Resource when slot.TargetKind == ParameterResourceKinds.Parameter => "parameter",
        ResourceManifestBindingKind.SecretReference => "secret",
        ResourceManifestBindingKind.Text or ResourceManifestBindingKind.WholeNumber
            or ResourceManifestBindingKind.DecimalNumber or ResourceManifestBindingKind.Logical => "literal",
        _ => null
    };

    private static IReadOnlyList<ResourceManifestDefinitionIssue> Invalid(string message) =>
        [new("connected_service_definition_invalid", message)];
}
