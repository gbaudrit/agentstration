using System.Text.Json;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Storage.Contracts;

namespace Agentstration.Storage;

public sealed class StorageTypeManifestDefinitionValidator : IResourceManifestDefinitionValidator
{
    public string Kind => StorageResourceKinds.StorageType;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition)
    {
        try
        {
            var type = StorageTypeManagementService.ValidateDefinitionMetadata(
                ResourceManifestSerializer.FromJsonStrict<StorageTypeProperties>(definition.GetRawText()));
            StorageTypeManagementService.ValidateVersionSet(type);
            foreach (var version in type.Versions)
            {
                if (version.Contribution is not null)
                    return [new("storage_contribution_invalid", "Only the authenticated provider may attest Storage type contributions.")];
                StorageTypeManagementService.ValidateVersionShape(version, CancellationToken.None);
            }
            return [];
        }
        catch (JsonException)
        {
            return [new("storage_type_definition_invalid", "The manifest does not match the Storage type definition schema.")];
        }
        catch (StorageException exception)
        {
            return [new(exception.Code, exception.Message)];
        }
    }
}
