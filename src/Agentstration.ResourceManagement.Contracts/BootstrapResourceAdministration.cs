using Agentstration.Resources;

namespace Agentstration.ResourceManagement.Contracts;

public sealed record BootstrapAdministrationResourceSelector
{
    public string? Kind { get; init; }
    public string? Name { get; init; }
    public ResourceNamespace? Namespace { get; init; }
    public BootstrapAdministrationExtensionReference? ExtensionRef { get; init; }
}
public sealed record BootstrapAdministrationExtensionReference(BootstrapAdministrationRegistration Registration,
    BootstrapAdministrationContribution? Contribution = null);
public sealed record BootstrapAdministrationRegistration(string? Name = null, ResourceNamespace? Namespace = null,
    string? Id = null, Guid? InstanceId = null);
public sealed record BootstrapAdministrationContribution(string Kind, string Id);
public sealed record BootstrapRelatedSelection(string Related);

public sealed record BootstrapActivationDefinition(BootstrapAdministrationResourceSelector Resource, bool? Enabled,
    BootstrapRelatedSelection? Selection = null, bool IncludeFuture = false);
