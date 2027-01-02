using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Infrastructure.Declarative;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Infrastructure.Provisioning;

internal sealed class FlowCatalogManifestDefinitionValidator : IResourceManifestDefinitionValidator
{
    public string Kind => FlowResourceKinds.Flow;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition)
    {
        try
        {
            var value = ResourceManifestSerializer.FromJsonStrict<DeclarativeFlowDefinition>(definition.GetRawText());
            if (value is not { Spec: DirectFlowDefinition { Target.Version.Length: > 0 }, Graph: null, Publish: true, Activate: false, Version.Length: <= 128 })
                return [new("flow_catalog_publication_unsupported", "This catalogue accepts an inactive, published direct Flow.")];

            FlowValidator.ValidateVersion(new(ResourceScopeRef.Instance, new("catalog-validation"), value.Version,
                value.Description, value.Spec, value.Metadata, DateTimeOffset.UnixEpoch));
            return [];
        }
        catch (JsonException)
        {
            return [new("flow_catalog_definition_invalid", "The manifest does not match the Flow definition schema.")];
        }
        catch (FlowValidationException exception)
        {
            return [new(exception.Code, exception.Message)];
        }
    }
}
