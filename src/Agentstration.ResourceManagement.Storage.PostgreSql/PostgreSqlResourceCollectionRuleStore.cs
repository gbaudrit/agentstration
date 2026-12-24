using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Security.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Agentstration.ResourceManagement.Storage.PostgreSql;

internal sealed class ResourceCollectionRuleRow
{
    public Guid ParentUid { get; set; }
    public required string OwnerScopeRef { get; set; }
    public required string Namespace { get; set; }
    public required string Kind { get; set; }
    public required string Payload { get; set; }
    public required string ETag { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class PostgreSqlResourceCollectionRuleStore(
    IDbContextFactory<ResourceManagementDbContext> contextFactory,
    ICurrentRequestContext requestContext, IResourceScopeResolver scopes,
    TimeProvider timeProvider, ISecurityAuditWriter audit) : IResourceCollectionRuleStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public async Task<StoredResourceCollectionRule?> GetAsync(ResourceAccessIdentity parent, CancellationToken token)
    {
        await EnsureCanReadAsync(parent.OwnerScopeRef, token);
        await using var context = await contextFactory.CreateDbContextAsync(token);
        var row = await context.Set<ResourceCollectionRuleRow>().AsNoTracking().SingleOrDefaultAsync(value =>
            value.ParentUid == parent.Uid && value.OwnerScopeRef == parent.OwnerScopeRef.Value
            && value.Namespace == parent.Namespace.Value && value.Kind == parent.Kind, token);
        return row is null ? null : Map(row);
    }
    public async Task<StoredResourceCollectionRule> PutAsync(ResourceCollectionRule rule, string? ifMatch, CancellationToken token)
    {
        EnsureCanWrite(rule.Parent.OwnerScopeRef);
        await using var context = await contextFactory.CreateDbContextAsync(token);
        var row = await context.Set<ResourceCollectionRuleRow>().SingleOrDefaultAsync(value => value.ParentUid == rule.Parent.Uid
            && value.OwnerScopeRef == rule.Parent.OwnerScopeRef.Value && value.Namespace == rule.Parent.Namespace.Value
            && value.Kind == rule.Parent.Kind, token);
        if (row is null && ifMatch is not null || row is not null && row.ETag != ifMatch)
            throw new ResourceConcurrencyException("The collection rule ETag does not match.");
        if (row is not null && (row.OwnerScopeRef != rule.Parent.OwnerScopeRef.Value
            || row.Namespace != rule.Parent.Namespace.Value || row.Kind != rule.Parent.Kind))
            throw new ResourceConcurrencyException("The collection rule identity does not match.");
        if (row is null)
        {
            row = new() { ParentUid = rule.Parent.Uid, OwnerScopeRef = rule.Parent.OwnerScopeRef.Value,
                Namespace = rule.Parent.Namespace.Value, Kind = rule.Parent.Kind, Payload = string.Empty, ETag = string.Empty };
            context.Add(row);
        }
        row.Payload = JsonSerializer.Serialize(rule, JsonOptions);
        row.ETag = $"\"{Guid.NewGuid():N}\"";
        row.UpdatedAt = timeProvider.GetUtcNow();
        try { await context.SaveChangesAsync(token); }
        catch (DbUpdateException) { throw new ResourceConcurrencyException("The collection rule changed concurrently."); }
        await audit.WriteAsync(new(SecurityAuditActions.ResourceCollectionDefaultsSet,
            TenantId: rule.Parent.OwnerScopeRef.Kind == ResourceScopeKind.Tenant ? rule.Parent.OwnerScopeRef.TargetId : null,
            WorkspaceId: rule.Parent.OwnerScopeRef.Kind == ResourceScopeKind.Workspace ? rule.Parent.OwnerScopeRef.TargetId : null), token);
        return Map(row);
    }
    private async Task EnsureCanReadAsync(ResourceScopeRef ownerScopeRef, CancellationToken cancellationToken)
    {
        if (requestContext.AccessMode is ControlPlaneAccessMode.System or ControlPlaneAccessMode.Instance)
        {
            if (requestContext.AccessMode == ControlPlaneAccessMode.Instance
                && ownerScopeRef != ResourceScopeRef.Instance)
                throw new InvalidOperationException($"The current Control Plane context cannot read scope '{ownerScopeRef}'.");
            return;
        }
        var currentRef = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.Tenant => ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
            _ => throw new InvalidOperationException("Control Plane access requires an explicit scope.")
        };
        var current = await scopes.ResolveAsync(currentRef, cancellationToken);
        if (current is null || ownerScopeRef != currentRef
            && !current.Ancestors.Any(value => value.Ref == ownerScopeRef))
            throw new InvalidOperationException($"The current Control Plane context cannot read scope '{ownerScopeRef}'.");
    }

    private void EnsureCanWrite(ResourceScopeRef ownerScopeRef)
    {
        var allowed = requestContext.AccessMode switch
        {
            ControlPlaneAccessMode.System => true,
            ControlPlaneAccessMode.Instance => ownerScopeRef == ResourceScopeRef.Instance,
            ControlPlaneAccessMode.TenantAdministration => ownerScopeRef == ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Tenant => ownerScopeRef == ResourceScopeRef.Tenant(requestContext.Current.TenantId),
            ControlPlaneAccessMode.Workspace => ownerScopeRef == ResourceScopeRef.Workspace(requestContext.Current.WorkspaceId),
            _ => false
        };
        if (!allowed) throw new InvalidOperationException($"The current Control Plane context cannot write scope '{ownerScopeRef}'.");
    }



    private static StoredResourceCollectionRule Map(ResourceCollectionRuleRow row) => new(
        JsonSerializer.Deserialize<ResourceCollectionRule>(row.Payload, JsonOptions)!, row.ETag, row.UpdatedAt);
}
