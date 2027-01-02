using System.Text.Json;
using Agentstration.ConnectedServices.Contracts;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Agentstration.ResourceManagement.Contracts;

namespace Agentstration.ConnectedServices;

public sealed class ConnectedServiceTypeManifestDefinitionValidator : IResourceManifestDefinitionValidator
{
    public string Kind => ConnectedServiceResourceKinds.ConnectedServiceType;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition)
    {
        try
        {
            var type = ConnectedServiceTypeManifestDefinition.Read<ConnectedServiceTypeProperties>(definition);
            ConnectedServiceTypeManagementService.ValidateDefinitionShape(type, portable: true);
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

public sealed class ConnectedServiceOperationTypeManifestDefinitionValidator : IResourceManifestDefinitionValidator
{
    public string Kind => ConnectedServiceResourceKinds.ConnectedServiceOperationType;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition)
    {
        try
        {
            var type = ConnectedServiceTypeManifestDefinition.Read<ConnectedServiceOperationTypeProperties>(definition);
            ConnectedServiceOperationTypeManagementService.ValidateDefinitionShape(type, portable: true);
            return [];
        }
        catch (JsonException)
        {
            return [new("connected_service_operation_type_definition_invalid", "The manifest does not match the operation type definition schema.")];
        }
        catch (ConnectedServiceOperationTypeValidationException exception)
        {
            return [new("connected_service_operation_type_definition_invalid", exception.Message)];
        }
    }
}

/// <summary>Reads portable types before Bootstrap binds the identities required by the persisted contracts.</summary>
public static class ConnectedServiceTypeManifestDefinition
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers = { AllowUnresolvedIdentity }
        }
    };

    public static T Read<T>(JsonElement definition) where T : class => definition.Deserialize<T>(Json)
        ?? throw new JsonException("The type manifest definition is missing.");

    private static void AllowUnresolvedIdentity(JsonTypeInfo type)
    {
        if (type.Type == typeof(ConnectedServiceDiscoveryFlowReference))
            type.Properties.Single(property => property.Name == "flowUid").IsRequired = false;
        else if (type.Type == typeof(ConnectedServiceOperationTypeReference))
            type.Properties.Single(property => property.Name == "typeUid").IsRequired = false;
    }
}
