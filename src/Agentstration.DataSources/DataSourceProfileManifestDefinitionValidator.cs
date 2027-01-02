using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.DataSources.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.DataSources;

public sealed class DataSourceProfileManifestDefinitionValidator : IResourceManifestBindingTemplateValidator
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    public string Kind => DataSourceResourceKinds.DataSourceProfile;

    public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) => ValidateTemplate(definition, []);

    public IReadOnlyList<ResourceManifestDefinitionIssue> ValidateTemplate(
        JsonElement definition, IReadOnlyList<ResourceManifestBindingUse> bindings)
    {
        try
        {
            if (definition.ValueKind != JsonValueKind.Object)
                return Invalid("The manifest must declare a Data Source Profile definition.");
            var template = JsonNode.Parse(definition.GetRawText())!.AsObject();
            foreach (var binding in bindings)
            {
                var path = binding.Path.Split('/');
                if (path.Length != 4 || path[1] is not ("toolBindings" or "discoveryToolBindings")
                    || template[path[1]] is not JsonArray list
                    || !int.TryParse(path[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    || index < 0 || index >= list.Count || list[index] is not JsonObject target
                    || SlotKind(path[3]) != binding.Slot.TargetKind || binding.Slot.TargetKind is null
                    || binding.Slot.Kind != ResourceManifestBindingKind.Resource || !binding.Slot.Required)
                    return Invalid("Data Source Profile slots must supply exact Tool or ToolProvider references.");
                target[path[3]] = JsonSerializer.SerializeToNode(
                    new ResourceReference("manifest-binding", ResourceScopeRef.Instance, ResourceNamespace.Default), Json);
            }

            var profile = ResourceManifestSerializer.FromJsonStrict<DataSourceProfileProperties>(template.ToJsonString());
            if (profile.AcquisitionFlow is null || !Exact(profile.AcquisitionFlow)
                || profile.DiscoveryFlow is { } discovery && !Exact(discovery))
                return Invalid("A Data Source Profile manifest must pin its Flow references by namespace and version. An omitted scope selects the profile owner.");
            if (profile.ToolBindings is null || profile.DiscoveryToolBindings is null
                || profile.ToolBindings.Concat(profile.DiscoveryToolBindings).Any(binding => binding is null
                    || !Exact(binding.Tool) || !Exact(binding.RequiredProvider)))
                return Invalid("A Data Source Profile manifest must pin each Tool and its required provider.");

            DataSourceProfileService.Validate(new()
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = Kind,
                ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = "manifest" },
                Definition = profile
            });
            return [];
        }
        catch (JsonException)
        {
            return Invalid("The manifest does not match the Data Source Profile definition schema.");
        }
        catch (DataSourceValidationException exception)
        {
            return [new(exception.Code, exception.Message)];
        }
    }

    public JsonElement WriteReference(ResourceManifestBindingUse binding, ResourceManifestBindingReference reference) =>
        binding.Slot.TargetKind == reference.Kind && reference.Version is null
            ? JsonSerializer.SerializeToElement(new ResourceReference(reference.Name, reference.ScopeRef, reference.Namespace), Json)
            : default;

    private static string? SlotKind(string field) => field switch
    {
        "tool" => ToolResourceKinds.Tool,
        "requiredProvider" => ToolResourceKinds.ToolProvider,
        _ => null
    };

    private static bool Exact(DataSourceFlowTarget flow) => !flow.UseActiveVersion
        && (flow.ScopeRef is not { } owner || owner != default) && flow.Namespace is not null
        && !string.IsNullOrWhiteSpace(flow.Version);

    private static bool Exact(ResourceReference? reference) => reference is { ScopeRef: { } owner, Namespace: not null }
        && owner != default && !string.IsNullOrWhiteSpace(reference.Name);

    private static IReadOnlyList<ResourceManifestDefinitionIssue> Invalid(string message) =>
        [new("data_source_profile_manifest_invalid", message)];
}
