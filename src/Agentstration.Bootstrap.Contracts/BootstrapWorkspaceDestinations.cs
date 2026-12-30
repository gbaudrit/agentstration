using Agentstration.Resources;

namespace Agentstration.Bootstrap.Contracts;

public sealed record BootstrapWorkspaceDestinationRequest(Guid TenantId, string Name, string DisplayName);

/// <summary>A symbolic destination checked against the selected Tenant, with no reserved or allocated Workspace identity.</summary>
public sealed record BootstrapWorkspaceDestination(
    Guid TenantId,
    string TenantDisplayName,
    BootstrapPlannedTarget Target,
    string DisplayName,
    IReadOnlyList<BootstrapInheritedResource> InheritedCandidates);

public sealed record BootstrapInheritedResource(
    string Kind, string Namespace, string Name, string DisplayName, ResourceScopeKind Owner);

public enum BootstrapWorkspaceDestinationError { InvalidTenant, InvalidName, InvalidDisplayName, NameConflict }

public sealed class BootstrapWorkspaceDestinationException(BootstrapWorkspaceDestinationError error)
    : BootstrapRequestException(error.ToString())
{
    public BootstrapWorkspaceDestinationError Error { get; } = error;
}

public interface IBootstrapWorkspaceDestinationService
{
    Task<BootstrapWorkspaceDestination> PreviewAsync(BootstrapWorkspaceDestinationRequest request, CancellationToken cancellationToken);
}
