using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Security;

namespace Agentstration.Web;

internal static class ScopedRoleEndpoints
{
    internal static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/roles", (string scopeRef, ScopedRoleService roles, CancellationToken token) =>
            ExecuteAsync(scopeRef, async scope => Results.Ok(await roles.ListAsync(scope, token))))
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation).Produces<ScopedRole[]>()
            .WithSummary("List role definitions at the requested scope");
        group.MapPut("/roles/{name}", (string name, string scopeRef, PutScopedRole command, ScopedRoleService roles, CancellationToken token) =>
            ExecuteAsync(scopeRef, async scope => Results.Ok(await roles.PutAsync(scope, name, command, token))))
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation).Produces<ScopedRole>()
            .WithSummary("Create or update a role definition at the requested scope");
        group.MapPut("/roles/{name}/assignments/{principalId:guid}",
            (string name, Guid principalId, string scopeRef, ScopedRoleService roles, CancellationToken token) =>
                ChangeAssignmentAsync(scopeRef, name, principalId, true, roles, token))
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation).Produces(StatusCodes.Status204NoContent)
            .WithSummary("Assign a role to a principal at the requested scope");
        group.MapDelete("/roles/{name}/assignments/{principalId:guid}",
            (string name, Guid principalId, string scopeRef, ScopedRoleService roles, CancellationToken token) =>
                ChangeAssignmentAsync(scopeRef, name, principalId, false, roles, token))
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation).Produces(StatusCodes.Status204NoContent)
            .WithSummary("Remove a role assignment at the requested scope");
    }

    private static Task<IResult> ChangeAssignmentAsync(string scopeRef, string name, Guid principalId, bool granted,
        ScopedRoleService roles, CancellationToken token) => ExecuteAsync(scopeRef, async scope =>
    {
        await roles.SetAssignmentAsync(scope, name, principalId, granted, token);
        return Results.NoContent();
    });

    private static async Task<IResult> ExecuteAsync(string rawScope, Func<ResourceScopeRef, Task<IResult>> action)
    {
        if (!ResourceScopeRef.TryParse(rawScope, out var scope))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "invalid_resource_scope");
        try { return await action(scope); }
        catch (AuthorizationDeniedException error) { return Results.Problem(statusCode: 403, title: "authorization_denied", detail: error.Message); }
        catch (KeyNotFoundException error) { return Results.Problem(statusCode: 404, title: "role_not_found", detail: error.Message); }
        catch (ResourceConcurrencyException error) { return Results.Problem(statusCode: 409, title: "role_conflict", detail: error.Message); }
        catch (ArgumentException error) { return Results.Problem(statusCode: 400, title: "role_validation_failed", detail: error.Message); }
    }
}
