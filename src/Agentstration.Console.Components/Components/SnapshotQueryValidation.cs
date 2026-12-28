using Agentstration.DataSources.Contracts;

namespace Agentstration.Web.Components;

internal static class SnapshotQueryValidation
{
    // Match the structural checks in DataSourceQueryService. References are resolved by the server.
    public static bool IsValid(DataSourceSnapshotPolicy? policy, DataSourceDocumentSelection selection,
        IReadOnlyList<DataSourceQueryField>? fields) =>
        policy is null || (!selection.Direct && selection.StorePublication is null && fields is { Count: > 0 }
            && Issues(policy).Count == 0);

    public static IReadOnlyDictionary<string, string> Issues(DataSourceSnapshotPolicy policy)
    {
        var issues = new Dictionary<string, string>(StringComparer.Ordinal);
        Check("Knowledge", Identifier(policy.Knowledge), "IdentifierRequired");
        Check("KnowledgeUid", policy.KnowledgeUid != Guid.Empty, "UidRequired");
        Check("Projection", Identifier(policy.Projection), "IdentifierRequired");
        Check("ProjectionUid", policy.ProjectionUid != Guid.Empty, "UidRequired");
        Check("Unit", Identifier(policy.Unit), "IdentifierRequired");
        Check("Major", policy.Major > 0, "PositiveMajor");
        Check("Members", policy.Members is { Count: > 0 and <= 64 } members
            && members.All(Identifier) && members.Distinct(StringComparer.Ordinal).Count() == members.Count, "DistinctMembers");
        Check("Modes", (policy.Current || policy.Exact) && (!policy.Discovery || policy.Exact), "SelectionModeRequired");
        return issues;

        void Check(string field, bool valid, string message)
        {
            if (!valid) issues.Add(field, message);
        }
    }

    private static bool Identifier(string? id) => id is { Length: > 0 and <= 200 }
        && !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl);
}
