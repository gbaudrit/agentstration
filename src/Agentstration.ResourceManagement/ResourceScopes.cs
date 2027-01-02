using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;

namespace Agentstration.ResourceManagement;

public sealed record ResourceScope(
    long Id,
    ResourceScopeRef Ref,
    ResourceScopeKind Kind,
    string TargetKey,
    long? ParentScopeId);

public sealed record ResolvedResourceScope(
    ResourceScope Scope,
    IReadOnlyList<ResourceScope> Ancestors)
{
    public IReadOnlyList<long> VisibleScopeIds => [Scope.Id, .. Ancestors.Select(value => value.Id)];
}

public interface IResourceScopeResolver
{
    Task<ResolvedResourceScope?> ResolveAsync(ResourceScopeRef scopeRef, CancellationToken cancellationToken);
}

public sealed record ResourceScopeTarget(
    ResourceScopeRef ScopeRef,
    ResourceScopeKind Kind,
    string DisplayName,
    bool CanWrite);

public sealed class ResourceScopeAccessDeniedException(ResourceScopeRef scopeRef)
    : Exception($"The current principal cannot administer resource scope '{scopeRef}'.");

public interface IResourceScopeOperations
{
    ResourceScopeRef? CurrentScopeRef => null;
    bool IsSystemContext => false;
    Task<bool> CanWriteAsync(ResourceScopeRef scopeRef, string permission, CancellationToken cancellationToken) => Task.FromResult(false);
    ResourceScopeRef DefaultScopeRef(string kind);
    ResourceScopeRef TargetScopeRef(ResourceScopeKind kind);
    Task<IReadOnlyList<ResourceScopeTarget>> ListTargetsAsync(string kind, string permission, CancellationToken cancellationToken);
    Task<T> WriteAsync<T>(Resource resource, ResourceScopeRef scopeRef, string permission, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken);
    Task<T> WriteAsync<T>(string kind, ResourceScopeRef scopeRef, string permission, Func<CancellationToken, Task<T>> operation, CancellationToken cancellationToken);
}

public sealed class ResourceScopePolicyException(string message) : Exception(message);

public static class ResourceScopePolicy
{
    private static readonly IReadOnlySet<ResourceScopeKind> InstanceTenantWorkspace =
        new HashSet<ResourceScopeKind>([ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace]);
    private static readonly IReadOnlySet<ResourceScopeKind> InstanceOnly =
        new HashSet<ResourceScopeKind>([ResourceScopeKind.Instance]);
    private static readonly IReadOnlySet<ResourceScopeKind> TenantOnly =
        new HashSet<ResourceScopeKind>([ResourceScopeKind.Tenant]);
    private static readonly IReadOnlySet<ResourceScopeKind> WorkspaceOnly =
        new HashSet<ResourceScopeKind>([ResourceScopeKind.Workspace]);

    public static IReadOnlySet<ResourceScopeKind> AllowedScopes(string kind) => kind switch
    {
        "Model" or "ModelProvider" or "ModelProviderDiscovery" or "RuntimeProfile" or "ExtensionEnrollmentPolicy" or "ExtensionConfiguration"
            or ResourceLifecycleKinds.PackArchiveVersion => InstanceOnly,
        "ModelProfile" => InstanceTenantWorkspace,
        "SourceProvider" => InstanceTenantWorkspace,
        "SourceRegistryRegistration" or "SourceRegistryObservedState" or "SourceRegistryRefreshRecord" => InstanceOnly,
        "Source" or "SourceVersion" or "SourceConfiguration" or "SourceObservedState" or "SourceImportRecord"
            or "SourceChannelSnapshot" or "SourceChannelObservedState" or "SourceChannelRefreshRecord" => InstanceTenantWorkspace,
        "Vault" or "Secret" or "Parameter" or "ConnectedServiceType" or "ConnectedService"
            or "ConnectedServiceOperationType" or "ConnectedServiceOperation"
            or ResourceLifecycleKinds.StorageTypeVersion or ResourceLifecycleKinds.ConnectedServiceTypeVersion
            or ResourceLifecycleKinds.ConnectedServiceOperationTypeVersion
            or "FunctionKind" or "TransformationFunction" or "StorageType" or "Storage" or "Store" or "StoreProfileDefinition"
            or "StoreProfileVersion" or "DataMaterialization" or "Projection" or "Knowledge" or "KnowledgeVersion" or "KnowledgeBinding" or "KnowledgeInstance"
            or "Schema" or "SchemaVersion" or "DataSource"
            or "KnowledgeToolExposureVersion" or "DataSourceProfile" or "DataSourceProfileRevision" or "DataSourceQuery" or "DataSourceQueryVersion" => InstanceTenantWorkspace,
        "ToolProvider" or "Tool" or "ToolSet" or "ToolSetVersion" or "ToolDefinition" or "ToolDefinitionVersion" => InstanceTenantWorkspace,
        "ToolCategory" or "ToolExecutionHook" or "ConnectedServiceOperationDiscovery" or "DataSourceAcquisition"
            or "DataSourceDiscovery" or "DataSourceAcquisitionTarget" => WorkspaceOnly,
        "Flow" or "FlowVersion" or "Agent" or "AgentRevision" or "System" => InstanceTenantWorkspace,
        "AgentDeployment" or "Trigger" => WorkspaceOnly,
        "InstalledPack" or "ExtensionRegistration" or "BootstrapApplication" or ResourceLifecycleKinds.AepOptionSetVersion => InstanceTenantWorkspace,
        "PackProject" or "PackProjectBuild" => WorkspaceOnly,
        _ => WorkspaceOnly
    };

    public static void EnsureAllowed(Resource resource, ResourceScopeRef scopeRef)
    {
        ArgumentNullException.ThrowIfNull(resource);
        EnsureAllowed(resource.Kind, scopeRef.Kind);
    }

    public static void EnsureAllowed(string kind, ResourceScopeKind scopeKind)
    {
        if (!AllowedScopes(kind).Contains(scopeKind))
            throw new ResourceScopePolicyException(
                $"Resource kind '{kind}' cannot be owned by a {scopeKind.ToString().ToLowerInvariant()} scope.");
    }
}

public static class ResourceScopeOwnership
{
    public static ResourceScopeRef RequireScope(this Resource resource, ResourceScopeKind expectedKind)
    {
        ArgumentNullException.ThrowIfNull(resource);
        if (resource.ScopeRef is not { } scopeRef || scopeRef.Kind != expectedKind)
            throw new InvalidOperationException($"Resource '{resource.Address}' must belong to a {expectedKind.ToString().ToLowerInvariant()} scope.");
        return scopeRef;
    }

    public static Guid RequireScopeTargetId(this Resource resource, ResourceScopeKind expectedKind) =>
        resource.RequireScope(expectedKind).TargetId
        ?? throw new InvalidOperationException($"A {expectedKind.ToString().ToLowerInvariant()} scope must have a target ID.");
}
