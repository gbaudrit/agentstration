using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Parameters;

public sealed class ParameterManifestDefinitionValidator : IResourceManifestBindingTemplateValidator
{
    public string Kind => ParameterResourceKinds.Parameter;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) =>
        ValidateDefinition(definition, ParameterManagementService.ValidateDefinition);

    public IReadOnlyList<ResourceManifestDefinitionIssue> ValidateTemplate(
        JsonElement definition, IReadOnlyList<ResourceManifestBindingUse> bindings) =>
        ValidateDefinition(definition, parameter =>
        {
            ParameterManagementService.ValidateDefinitionMetadata(parameter);
            ResourceManifestBindingKind? valueKind = parameter.ValueType switch
            {
                ParameterValueType.Text => ResourceManifestBindingKind.Text,
                ParameterValueType.WholeNumber => ResourceManifestBindingKind.WholeNumber,
                ParameterValueType.DecimalNumber => ResourceManifestBindingKind.DecimalNumber,
                ParameterValueType.Logical => ResourceManifestBindingKind.Logical,
                _ => null
            };
            if (valueKind is null || bindings is not [{ Path: "/value", Slot: { Required: true } slot }]
                || slot.Kind != valueKind)
                throw new ParameterManagementException("A Parameter template can bind its required value to one scalar slot matching its value type.");
        });

    private static IReadOnlyList<ResourceManifestDefinitionIssue> ValidateDefinition(
        JsonElement definition, Action<ParameterProperties> validate)
    {
        try
        {
            var parameter = ResourceManifestSerializer.FromJsonStrict<ParameterProperties>(definition.GetRawText());
            validate(parameter);
            return [];
        }
        catch (JsonException)
        {
            return [new("parameter_definition_invalid", "The manifest does not match the Parameter definition schema.")];
        }
        catch (ParameterManagementException exception)
        {
            return [new("parameter_definition_invalid", exception.Message)];
        }
    }
}
