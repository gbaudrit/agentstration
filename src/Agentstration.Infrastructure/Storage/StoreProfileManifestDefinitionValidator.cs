using System.Text.Json;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Storage;

public sealed class StoreProfileManifestDefinitionValidator : IResourceManifestDefinitionValidator
{
    public string Kind => StoreProfileKinds.Definition;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition)
    {
        try
        {
            var draft = ResourceManifestSerializer.FromJsonStrict<StoreProfileBootstrapResourceHandler.Declaration>(definition.GetRawText());
            if (draft.Publish is not null)
                return [new(BootstrapResourceDependencyFamilies.CombinedStoreProfilePublication, "Publish the Store profile through its separate approved operation.")];
            if (draft.Storage is null || !Identifier(draft.Storage.Name) || !Identifier(draft.StoreType) || !Identifier(draft.StoreTypeVersion))
                return [new("store_profile_definition_invalid", "The Store profile draft requires a Storage address and an exact Store type and version.")];
            StoreProfileManagementService.ValidateDraftShape(draft.DisplayName, draft.Description, draft.Options, draft.Operations,
                draft.MinimumDeletionGuarantee);
            return [];
        }
        catch (JsonException)
        {
            return [new("store_profile_definition_invalid", "The manifest does not match the Store profile draft definition schema.")];
        }
        catch (StoreException exception)
        {
            return [new(exception.Code, exception.Message)];
        }
    }

    private static bool Identifier(string? value) => value is { Length: >= 1 and <= 128 }
        && char.IsAsciiLetterOrDigit(value[0])
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '_' or '+');
}
