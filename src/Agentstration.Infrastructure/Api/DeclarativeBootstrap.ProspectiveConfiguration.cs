using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.Web.Hosting;

public sealed partial class DeclarativeBootstrapService
{
    internal async Task<(BootstrapResourceDocument Document, string? Digest)> PreviewProspectiveModelAsync(
        BootstrapResourceDocument resource, string? profile, IReadOnlyList<LoadedBootstrapProfile> profiles,
        IReadOnlyList<BootstrapInputSelection> selections, ResourceScopeRef tenant, List<BootstrapConfigurationInput> inputs,
        CancellationToken cancellationToken)
    {
        var (document, input, digest) = BindProspectiveModelInput(resource, profile, selections, tenant);
        if (input is not null) inputs.Add(input);
        if (resource.Kind == ModelResourceKinds.ModelProfile && input?.Configured != false)
            await BootstrapVariantSelection.ValidateCapabilitiesAsync(profiles, document, tenant, modelProfiles, cancellationToken, prospective: true);
        return (document, digest);
    }

    internal (BootstrapResourceDocument Document, BootstrapConfigurationInput? Input, string? Digest) BindProspectiveModelInput(
        BootstrapResourceDocument resource, string? profile, IReadOnlyList<BootstrapInputSelection> selections, ResourceScopeRef owner)
    {
        if (profile is null || resource.Kind != ModelResourceKinds.ModelProfile
            || JsonNode.Parse(resource.Definition.GetRawText()) is not JsonObject definition
            || definition["model"] is not JsonObject model || model["name"] is not JsonObject { Count: 1 } wrapper
            || wrapper["valueFrom"] is not JsonObject initializer)
            return (resource, null, null);

        if (initializer.Any(item => item.Key is not ("configuration" or "type" or "default"))
            || initializer["configuration"] is not JsonValue keyNode || !keyNode.TryGetValue<string>(out var key)
            || string.IsNullOrWhiteSpace(key) || key.Length > 512
            || !key.StartsWith(BootstrapResourcePreparation.ParametersRoot, StringComparison.OrdinalIgnoreCase)
            || (initializer["type"]?.GetValue<string>() ?? "string") != "string")
            throw new DeclarativeBootstrapException("bootstrap_configuration_key_invalid");

        var selection = selections.SingleOrDefault(value => value.Profile == profile && value.Configuration == key);
        var value = selection is null ? BootstrapResourcePreparation.ReadOrdinaryConfiguration(configuration[key], initializer, "string")
            : selection is { Kind: "literal", Resource: null, Literal: { } literal } ? JsonNode.Parse(literal.GetRawText())
            : throw new DeclarativeBootstrapException("bootstrap_input_selection_invalid");
        var input = new BootstrapConfigurationInput(profile, resource.Metadata.Name, key, "string", false, value is not null, owner, resource.Metadata.Namespace);
        if (value is null) return (resource, input, null);
        BootstrapResourcePreparation.ValidateValue(value, "string");
        model["name"] = value;
        var digest = ResourceManifestCatalogReader.CanonicalDigest(JsonSerializer.SerializeToElement(new { profile, key, value, provider = definition["provider"] }, JsonOptions));
        return (resource with { Definition = JsonSerializer.SerializeToElement(definition, JsonOptions) }, input, digest);
    }
}
