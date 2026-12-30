using System.Text.Json.Serialization;
using Agentstration.Resources;

namespace Agentstration.Bootstrap.Contracts;

public sealed record BootstrapInfrastructureChoice(IReadOnlyList<BootstrapInfrastructureVariant> Variants, string? DefaultVariant = null);

public sealed record BootstrapInfrastructureVariant(string Name, IReadOnlyList<string> ResourceFiles,
    IReadOnlyList<BootstrapInfrastructureModelRole> ModelRoles, IReadOnlyList<BootstrapProfileUnitRoot>? UnitRoots = null);

[JsonConverter(typeof(JsonStringEnumConverter<BootstrapModelRole>))]
public enum BootstrapModelRole
{
    [JsonStringEnumMemberName("toolChat")] ToolChat,
    [JsonStringEnumMemberName("jsonClassification")] JsonClassification
}

public sealed record BootstrapInfrastructureModelRole(BootstrapModelRole Role, ResourceReference ModelProfile);
