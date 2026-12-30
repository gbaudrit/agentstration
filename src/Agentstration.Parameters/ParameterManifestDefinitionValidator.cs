using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.Parameters;

public sealed class ParameterManifestDefinitionValidator : IResourceManifestDefinitionValidator
{
    public string Kind => ParameterResourceKinds.Parameter;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition)
    {
        try
        {
            var parameter = ResourceManifestSerializer.FromJsonStrict<ParameterProperties>(definition.GetRawText());
            ParameterManagementService.ValidateDefinition(parameter);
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
