using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Tools;

public sealed class ToolSetManifestDefinitionValidator : IResourceManifestBindingTemplateValidator
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public string Kind => ToolResourceKinds.ToolSet;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) => ValidateTemplate(definition, []);

    public IReadOnlyList<ResourceManifestDefinitionIssue> ValidateTemplate(
        JsonElement definition, IReadOnlyList<ResourceManifestBindingUse> bindings)
    {
        if (definition.ValueKind != JsonValueKind.Object)
            return Invalid("The manifest must declare a ToolSet definition.");

        try
        {
            var template = JsonNode.Parse(definition.GetRawText())!.AsObject();
            foreach (var binding in bindings)
            {
                var path = binding.Path.Split('/');
                if (path.Length != 4 || path[1] != "members" || path[3] != "tool"
                    || template["members"] is not JsonArray members
                    || !int.TryParse(path[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || index < 0 || index >= members.Count || members[index] is not JsonObject member
                    || binding.Slot.Kind != ResourceManifestBindingKind.Resource || !binding.Slot.Required
                    || binding.Slot.TargetKind != ToolResourceKinds.Tool)
                    return Invalid("ToolSet slots must supply exact Tool references for members.");

                member["tool"] = JsonSerializer.SerializeToNode(
                    new ResourceReference("manifest-tool-" + path[2], ResourceScopeRef.Instance, ResourceNamespace.Default), Json);
            }

            var properties = ResourceManifestSerializer.FromJsonStrict<ToolSetProperties>(template.ToJsonString());
            if (properties.Members is null || properties.Members.Any(member => member?.Tool is not
                { ScopeRef: { } scope, Namespace: not null } || scope == default))
                return Invalid("Each ToolSet member must identify a Tool by scope and namespace.");

            ToolSetService.Validate(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = Kind,
                ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "manifest" },
                Definition = properties
            });
            return [];
        }
        catch (JsonException)
        {
            return Invalid("The manifest does not match the ToolSet definition schema.");
        }
        catch (ToolSetValidationException exception)
        {
            return [new(exception.Code, exception.Message)];
        }
    }

    public JsonElement WriteReference(ResourceManifestBindingUse binding, ResourceManifestBindingReference reference) =>
        binding.Slot.TargetKind == ToolResourceKinds.Tool && reference.Kind == ToolResourceKinds.Tool && reference.Version is null
            ? JsonSerializer.SerializeToElement(new ResourceReference(reference.Name, reference.ScopeRef, reference.Namespace), Json)
            : default;

    private static IReadOnlyList<ResourceManifestDefinitionIssue> Invalid(string message) =>
        [new("tool_set_manifest_invalid", message)];
}
