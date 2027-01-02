using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Bootstrap.Contracts;

public sealed record BootstrapInfrastructureChoice(IReadOnlyList<BootstrapInfrastructureVariant> Variants, string? DefaultVariant = null);

public sealed record BootstrapInfrastructureVariant(string Name, IReadOnlyList<string> ResourceFiles,
    IReadOnlyList<BootstrapInfrastructureModelRole> ModelRoles, IReadOnlyList<BootstrapProfileUnitRoot>? UnitRoots = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderContributionId { get; init; }
}

[JsonConverter(typeof(JsonStringEnumConverter<BootstrapModelRole>))]
public enum BootstrapModelRole
{
    [JsonStringEnumMemberName("toolChat")] ToolChat,
    [JsonStringEnumMemberName("jsonClassification")] JsonClassification
}

public sealed record BootstrapInfrastructureModelRole(BootstrapModelRole Role, ResourceReference ModelProfile);

/// <summary>Model selection declared by a verified Model Profile in one infrastructure variant.</summary>
public sealed record BootstrapInfrastructureModelInput(string Variant, BootstrapModelRole Role,
    ResourceReference? Provider, string? Configuration, string? FixedModel, string? DefaultModel, string? OutputFormat)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProviderBinding { get; init; }
}
