using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.ConnectedServices;

public sealed class ConnectedServiceTypeManifestDefinitionValidator : IResourceManifestDefinitionValidator
{
    public string Kind => ConnectedServiceResourceKinds.ConnectedServiceType;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition)
    {
        try
        {
            var type = ResourceManifestSerializer.FromJsonStrict<ConnectedServiceTypeProperties>(definition.GetRawText());
            ConnectedServiceTypeManagementService.ValidateDefinitionShape(type);
            return [];
        }
        catch (JsonException)
        {
            return [new("connected_service_type_definition_invalid", "The manifest does not match the Connected Service type definition schema.")];
        }
        catch (ConnectedServiceTypeValidationException exception)
        {
            return [new("connected_service_type_definition_invalid", exception.Message)];
        }
    }
}
