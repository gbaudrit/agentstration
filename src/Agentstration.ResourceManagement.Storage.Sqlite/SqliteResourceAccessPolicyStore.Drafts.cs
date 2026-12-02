using Microsoft.Data.Sqlite;
using System.Data;
using System.Text.Json;
using Agentstration.ResourceManagement.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.Sqlite;

public sealed partial class SqliteResourceAccessPolicyStore
{
    public async Task CommitAsync(ResourceAccessAdministrationCommit commit, CancellationToken token)
    {
        try { await CommitCoreAsync(commit, token); }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6 or 19)
        { throw new ResourceConcurrencyException("The reviewed access draft changed concurrently."); }
    }

    private async Task CommitCoreAsync(ResourceAccessAdministrationCommit commit, CancellationToken token)
    {
        EnsureCanWrite(commit.Parent.OwnerScopeRef);
        if (commit.ExpectedPolicies.Count > 1001 || commit.Policies.Count > 1001 || commit.DeletePolicies.Count > 1000
            || commit.DeletePolicies.Select(value => value.Uid).Distinct().Count() != commit.DeletePolicies.Count
            || commit.DeletePolicies.Any(value => value.Uid == commit.Parent.Uid
                || commit.Policies.Any(policy => policy.Resource.Uid == value.Uid)
                || !commit.ExpectedPolicies.Any(expected => expected.Resource.Uid == value.Uid
                    && expected.Resource.OwnerScopeRef == value.OwnerScopeRef && expected.Resource.Namespace == value.Namespace && expected.Resource.Kind == value.Kind))
            || !commit.ExpectedPolicies.Any(value => value.Resource.Uid == commit.Parent.Uid)
            || commit.Policies.Select(value => value.Resource.Uid).Distinct().Count() != commit.Policies.Count
            || commit.ExpectedPolicies.Select(value => value.Resource.Uid).Distinct().Count() != commit.ExpectedPolicies.Count
            || commit.ExpectedPolicies.Any(value => value.Resource.OwnerScopeRef != commit.Parent.OwnerScopeRef)
            || commit.Policies.Any(value => !commit.ExpectedPolicies.Any(expected => expected.Resource.Uid == value.Resource.Uid && expected.Resource.OwnerScopeRef == value.Resource.OwnerScopeRef
                && expected.Resource.Namespace == value.Resource.Namespace && expected.Resource.Kind == value.Resource.Kind))
            || commit.Defaults is { } defaults && defaults.Parent != commit.Parent)
            throw new ResourceAccessPolicyException("related_access_draft_invalid", "The atomic draft must contain exact same-owner reviewed identities.");
        await using var context = await contextFactory.CreateDbContextAsync(token);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
        var rows = new Dictionary<Guid, ResourceAccessPolicyRow?>();
        foreach (var expected in commit.ExpectedPolicies)
        {
            var identity = expected.Resource;
            var row = await context.ResourceAccessPolicies.SingleOrDefaultAsync(value => value.ResourceUid == identity.Uid
                && value.OwnerScopeRef == identity.OwnerScopeRef.Value && value.Namespace == identity.Namespace.Value
                && value.Kind == identity.Kind, token);
            if (row?.ETag != expected.ETag) throw new ResourceConcurrencyException("A reviewed access policy changed.");
            rows.Add(identity.Uid, row);
        }
        var parent = commit.Parent;
        var defaultRow = await context.Set<ResourceCollectionRuleRow>().SingleOrDefaultAsync(value => value.ParentUid == parent.Uid
            && value.OwnerScopeRef == parent.OwnerScopeRef.Value && value.Namespace == parent.Namespace.Value && value.Kind == parent.Kind, token);
        if (defaultRow?.ETag != commit.DefaultsETag) throw new ResourceConcurrencyException("The collection defaults changed.");
        foreach (var policy in commit.Policies)
        {
            var row = rows[policy.Resource.Uid];
            if (row is null)
            {
                row = new() { ResourceUid = policy.Resource.Uid, OwnerScopeRef = policy.Resource.OwnerScopeRef.Value,
                    Namespace = policy.Resource.Namespace.Value, Kind = policy.Resource.Kind, GrantsJson = "[]", ETag = string.Empty };
                context.Add(row);
            }
            row.Generation = policy.Resource.Generation;
            row.Version = policy.Resource.Version;
            row.GrantsJson = Serialize(policy.Grants);
            row.AllDescendantActionsJson = JsonSerializer.Serialize(policy.AllDescendantActions, JsonOptions);
            row.ETag = NewETag(); row.UpdatedAt = timeProvider.GetUtcNow();
        }
        foreach (var identity in commit.DeletePolicies)
            if (rows[identity.Uid] is { } obsolete) context.Remove(obsolete);
        if (commit.Defaults is { } rule)
        {
            if (defaultRow is null)
            {
                defaultRow = new() { ParentUid = parent.Uid, OwnerScopeRef = parent.OwnerScopeRef.Value,
                    Namespace = parent.Namespace.Value, Kind = parent.Kind, Payload = string.Empty, ETag = string.Empty };
                context.Add(defaultRow);
            }
            defaultRow.Payload = JsonSerializer.Serialize(rule, JsonOptions);
            defaultRow.ETag = NewETag(); defaultRow.UpdatedAt = timeProvider.GetUtcNow();
        }
        await SaveAsync(context, token);
        await transaction.CommitAsync(token);
    }
}
