using Agentstration.Identity.Contracts;
using Agentstration.Resources;

namespace Agentstration.Knowledge;

public static class KnowledgePermissions
{
    public const string ReadToolExposure = "knowledge-tool-exposures/read";
    public const string ReadToolProposal = "knowledge-tool-exposures/read-proposal";
    public const string PublishToolExposure = "knowledge-tool-exposures/publish";
    public const string StartProjection = "knowledge-projections/start";
    public const string ListProjections = "knowledge-projections/list";
    public const string ReadProjection = "knowledge-projections/read";
    public const string ListSnapshots = "knowledge-snapshots/list";
    public const string ReadSnapshot = "knowledge-snapshots/read-metadata";
    public const string ReadActiveSnapshot = "knowledge-snapshots/read-active";
    public const string SetActiveSnapshot = "knowledge-snapshots/set-active";
    public const string Describe = "knowledge-content/describe";
    public const string DescribeDocuments = "knowledge-content/read-document-capabilities";
    public const string Read = "knowledge-content/read";
    public const string Query = "knowledge-content/query";
    public const string QueryDocuments = "knowledge-content/query-documents";
    public const string SearchRegex = "knowledge-content/search-regex";
    public const string Search = "knowledge-content/search";
    public const string ReadStatus = "knowledge-content/read-status";

    public static IReadOnlyList<ScopedPermissionDefinition> Definitions { get; } =
    [
        Define(ReadToolExposure, AuthorizationPermissions.ResourcesRead),
        Define(ReadToolProposal, AuthorizationPermissions.ResourcesRead),
        Define(PublishToolExposure, AuthorizationPermissions.ResourcesWrite),
        Define(StartProjection, AuthorizationPermissions.RunsExecute),
        Define(ListProjections, AuthorizationPermissions.RunsRead),
        Define(ReadProjection, AuthorizationPermissions.RunsRead),
        Define(ListSnapshots, AuthorizationPermissions.RunsRead),
        Define(ReadSnapshot, AuthorizationPermissions.RunsRead),
        Define(ReadActiveSnapshot, AuthorizationPermissions.RunsRead),
        Define(SetActiveSnapshot, AuthorizationPermissions.ResourcesWrite),
        Define(Describe, AuthorizationPermissions.RunsRead),
        Define(DescribeDocuments, AuthorizationPermissions.RunsRead),
        Define(Read, AuthorizationPermissions.RunsExecute) with { AdditionalBuiltInGrant = AuthorizationPermissions.ArtifactsReadContent },
        Define(Query, AuthorizationPermissions.RunsExecute),
        Define(QueryDocuments, AuthorizationPermissions.RunsExecute),
        Define(SearchRegex, AuthorizationPermissions.RunsExecute) with { AdditionalBuiltInGrant = AuthorizationPermissions.ArtifactsReadContent },
        Define(Search, AuthorizationPermissions.RunsExecute),
        Define(ReadStatus, AuthorizationPermissions.RunsRead)
    ];

    private static ScopedPermissionDefinition Define(string permission, string builtInGrant) =>
        new(permission, [ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace], builtInGrant, AllowLegacyTokenGrant: false);
}
