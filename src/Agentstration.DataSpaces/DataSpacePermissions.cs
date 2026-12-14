using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.DataSpaces;

public static class DataSpacePermissions
{
    public const string List = "data-spaces/list";
    public const string Read = "data-spaces/read";
    public const string Create = "data-spaces/create";
    public const string Delete = "data-spaces/delete";
    public const string AdoptModel = "data-spaces/adopt-model";
    public const string Ingest = "data-spaces/ingest";
    public const string UpdateRecords = "data-spaces/update-records";
    public const string DeleteRecords = "data-spaces/delete-records";
    public const string ReplaceHead = "data-spaces/replace-head";
    public const string PublishIngestionTool = "data-spaces/publish-ingestion-tool";
    public const string ListMaterializations = "data-materializations/list";
    public const string ReadMaterialization = "data-materializations/read";
    public const string PublishMaterialization = "data-materializations/publish-version";
    public const string BindMaterialization = "data-materializations/bind";

    public static IReadOnlyList<ScopedPermissionDefinition> Definitions { get; } =
    [
        Define(List, AuthorizationPermissions.ResourcesRead),
        Define(Read, AuthorizationPermissions.ResourcesRead),
        Define(Create, AuthorizationPermissions.ResourcesWrite),
        Define(Delete, AuthorizationPermissions.ResourcesDelete),
        Define(AdoptModel, AuthorizationPermissions.ResourcesWrite),
        WriteRecords(Ingest),
        WriteRecords(UpdateRecords),
        WriteRecords(DeleteRecords),
        WriteRecords(ReplaceHead),
        new(PublishIngestionTool, [ResourceScopeKind.Workspace], AuthorizationPermissions.ResourcesWrite, AllowLegacyTokenGrant: false),
        Define(ListMaterializations, AuthorizationPermissions.ResourcesRead),
        Define(ReadMaterialization, AuthorizationPermissions.ResourcesRead),
        Define(PublishMaterialization, AuthorizationPermissions.ResourcesWrite),
        Define(BindMaterialization, AuthorizationPermissions.ResourcesWrite)
    ];

    private static ScopedPermissionDefinition Define(string permission, string builtInGrant) =>
        new(permission, [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace], builtInGrant, AllowLegacyTokenGrant: false);

    private static ScopedPermissionDefinition WriteRecords(string permission) =>
        Define(permission, AuthorizationPermissions.ResourcesWrite) with { AdditionalBuiltInGrant = AuthorizationPermissions.RunsExecute };
}
