using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.DataSources;

public static class DataSourcePermissions
{
    public const string StartAcquisition = "data-source-acquisitions/start";
    public const string ListAcquisitions = "data-source-acquisitions/list";
    public const string ReadAcquisition = "data-source-acquisitions/read";
    public const string ReadSamplePayload = "source-samples/read-payload";
    public const string ListQueries = "data-source-queries/list";
    public const string ReadQuery = "data-source-queries/read";
    public const string CreateQuery = "data-source-queries/create";
    public const string UpdateQuery = "data-source-queries/update";
    public const string ListQueryVersions = "data-source-queries/list-versions";
    public const string ExecuteQuery = "data-source-queries/execute";
    public const string PublishQueryVersion = "data-source-queries/publish-version";
    public const string PublishQueryTool = "data-source-queries/publish-tool";
    public const string SetQueryExposure = "data-source-queries/set-exposure";

    public static IReadOnlyList<ScopedPermissionDefinition> Definitions { get; } =
    [
        Define(StartAcquisition, AuthorizationPermissions.RunsExecute),
        Define(ListAcquisitions, AuthorizationPermissions.RunsRead),
        Define(ReadAcquisition, AuthorizationPermissions.RunsRead),
        Define(ReadSamplePayload, AuthorizationPermissions.RunsExecute),
        Define(ListQueries, AuthorizationPermissions.ResourcesRead),
        Define(ReadQuery, AuthorizationPermissions.ResourcesRead),
        Define(CreateQuery, AuthorizationPermissions.ResourcesWrite),
        Define(UpdateQuery, AuthorizationPermissions.ResourcesWrite),
        Define(ListQueryVersions, AuthorizationPermissions.ResourcesRead),
        Define(ExecuteQuery, AuthorizationPermissions.RunsExecute),
        Define(PublishQueryVersion, AuthorizationPermissions.ResourcesWrite),
        Define(PublishQueryTool, AuthorizationPermissions.ResourcesWrite),
        Define(SetQueryExposure, AuthorizationPermissions.ResourcesWrite)
    ];

    private static ScopedPermissionDefinition Define(string permission, string builtInGrant) =>
        new(permission, [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace], builtInGrant, AllowLegacyTokenGrant: false);
}
