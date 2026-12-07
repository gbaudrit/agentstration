using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Configuration;
using Agentstration.Web.Hosting;
using Agentstration.Web.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Agentstration.Web;

public static class IdentityEndpoints
{
    public static IEndpointRouteBuilder MapAgentstrationIdentityApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/identity").RequireAuthorization(AgentstrationPolicies.Authenticated);
        group.MapGet("/permissions", ListEffectivePermissionsAsync)
            .RequireAuthorization(AgentstrationPolicies.ScopedOperation).Produces<string[]>()
            .WithSummary("List effective action permissions for the requested scope");
        ScopedRoleEndpoints.Map(group);
        group.MapGet("/context", GetConsoleContextAsync)
            .RequireAuthorization(AgentstrationPolicies.ConsoleContextReader);
        group.MapGet("/administration-capabilities", GetAdministrationCapabilitiesAsync)
            .RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapGet("/preferences", GetPreferencesAsync).RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapPut("/preferences", UpdatePreferencesAsync).RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapPost("/context/workspace", SelectWorkspaceAsync).RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapPost("/context/selection", SelectConsoleContextAsync).RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapGet("/pat", ListPersonalAccessTokensAsync).RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapPost("/pat", CreatePersonalAccessTokenAsync).RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        group.MapPost("/pat/{tokenId:guid}/rotate", RotatePersonalAccessTokenAsync)
            .RequireAuthorization(AgentstrationPolicies.InteractiveUser)
            .Produces<CreatedPersonalAccessTokenResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithSummary("Replace an account-managed personal access token without increasing its grants");
        group.MapDelete("/pat", RevokeAllPersonalAccessTokensAsync).RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapDelete("/pat/{tokenId:guid}", RevokePersonalAccessTokenAsync).RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapGet("/organization/structure", async (IdentityAdministrationService service, CancellationToken token) =>
            Results.Ok(await service.GetStructureAsync(token))).RequireAuthorization(AgentstrationPolicies.AuthorizationReader);
        group.MapPost("/tenants", CreateTenantAsync).RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        // The service authorizes the explicit parent in Instance, Tenant and Workspace contexts.
        group.MapPost("/organization/workspaces", CreateTenantWorkspaceAsync).RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        group.MapGet("/organization", async (IdentityAdministrationService service, CancellationToken token) =>
            Results.Ok(ToResponse(await service.GetCurrentAsync(token)))).RequireAuthorization(AgentstrationPolicies.AuthorizationReader);
        group.MapGet("/workspaces", async (IdentityAdministrationService service, CancellationToken token) =>
            Results.Ok(await service.ListWorkspacesAsync(token))).RequireAuthorization(AgentstrationPolicies.AuthorizationReader);
        group.MapGet("/workspaces/{workspaceId:guid}", GetWorkspaceAsync)
            .RequireAuthorization(AgentstrationPolicies.WorkspaceReader);
        group.MapPost("/workspaces", CreateWorkspaceAsync).RequireAuthorization(AgentstrationPolicies.WorkspaceAdmin);
        group.MapGet("/workspaces/{workspaceId:guid}/memberships", ListWorkspaceMembershipsAsync)
            .RequireAuthorization(AgentstrationPolicies.AuthorizationReader);
        group.MapPut("/workspaces/{workspaceId:guid}/memberships/{principalId:guid}", SetWorkspaceMembershipAsync)
            .RequireAuthorization(AgentstrationPolicies.AuthorizationAdmin);
        group.MapDelete("/workspaces/{workspaceId:guid}/memberships/{principalId:guid}", RemoveWorkspaceMembershipAsync)
            .RequireAuthorization(AgentstrationPolicies.AuthorizationAdmin);
        group.MapGet("/members", async (IdentityAdministrationService service, CancellationToken token) =>
            Results.Ok((await service.GetCurrentAsync(token)).Members.Select(ToResponse).ToArray())).RequireAuthorization(AgentstrationPolicies.AuthorizationReader);
        group.MapGet("/platform", () => Results.Ok(new { role = "PlatformAdmin" }))
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapGet("/platform-administrators", async (PlatformAdministratorAdministrationService service, CancellationToken token) =>
            Results.Ok((await service.ListAsync(token)).Select(ToResponse).ToArray()))
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapPut("/platform-administrators/{principalId:guid}", GrantPlatformAdministratorAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapDelete("/platform-administrators/{principalId:guid}", RevokePlatformAdministratorAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapGet("/principals/{principalId:guid}/instance-administration", GetInstancePrincipalAdministrationAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin)
            .WithSummary("Read Instance administration details for a principal")
            .Produces<InstancePrincipalAdministrationResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
        group.MapGet("/principals/{principalId:guid}/external-identities", ListExternalIdentitiesAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapPost("/principals/{principalId:guid}/external-identities", LinkExternalIdentityAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapDelete("/principals/{principalId:guid}/external-identities/{externalIdentityId:guid}", UnlinkExternalIdentityAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapGet("/principals/{principalId:guid}/pat", ListPrincipalPersonalAccessTokensAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapDelete("/principals/{principalId:guid}/pat", RevokeAllPrincipalPersonalAccessTokensAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapDelete("/principals/{principalId:guid}/pat/{tokenId:guid}", RevokePrincipalPersonalAccessTokenAsync)
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        group.MapGet("/audit-events", ListSecurityAuditAsync).RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        endpoints.MapPost("/bff/identity/context/workspace", SelectWorkspaceAsync)
            .RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        endpoints.MapPost("/bff/identity/context/selection", SelectConsoleContextAsync)
            .RequireAuthorization(AgentstrationPolicies.InteractiveUser);
        return endpoints;
    }

    private static async Task<IResult> ListEffectivePermissionsAsync(
        string scopeRef,
        IScopedAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        if (!ResourceScopeRef.TryParse(scopeRef, out var scope))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "invalid_resource_scope");
        return Results.Ok(await authorization.ListEffectiveAsync(scope, cancellationToken));
    }

    private static async Task<IResult> ListSecurityAuditAsync(int? limit, SecurityAuditService service, CancellationToken token)
    {
        try { return Results.Ok(await service.ListLatestAsync(limit ?? 100, token)); }
        catch (AuthorizationDeniedException error) { return Results.Problem(statusCode: 403, title: "authorization_denied", detail: error.Message); }
    }

    private static async Task<IResult> GetConsoleContextAsync(
        HttpRequest request,
        IdentityExperienceService service,
        CancellationToken cancellationToken)
    {
        ResourceScopeRef? selected = null;
        var rawScopeRef = request.Headers[RequestContextMiddleware.ConsoleContextHeader].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(rawScopeRef))
        {
            try { selected = ResourceScopeRef.Parse(rawScopeRef); }
            catch (ArgumentException)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status403Forbidden,
                    title: "console_context_access_denied",
                    detail: "The requested Console context is invalid or unavailable.");
            }
        }
        try
        {
            return Results.Ok(ToResponse(await service.GetContextAsync(selected, cancellationToken)));
        }
        catch (AuthorizationDeniedException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "console_context_access_denied",
                detail: "The requested Console context is invalid or unavailable.");
        }
    }

    private static async Task<IResult> ListPersonalAccessTokensAsync(
        PersonalAccessTokenService service,
        TimeProvider timeProvider,
        CancellationToken cancellationToken) =>
        Results.Ok((await service.ListCurrentAsync(cancellationToken)).Select(token => ToResponse(token, timeProvider.GetUtcNow())));

    private static async Task<IResult> RotatePersonalAccessTokenAsync(Guid tokenId, PersonalAccessTokenService service,
        TimeProvider timeProvider, HttpResponse response, CancellationToken cancellationToken)
    {
        try
        {
            var replacement = await service.RotateCurrentAsync(tokenId, cancellationToken);
            response.Headers.CacheControl = "no-store";
            return Results.Created($"/api/identity/pat/{replacement.Metadata.Id:D}",
                new CreatedPersonalAccessTokenResponse(ToResponse(replacement.Metadata, timeProvider.GetUtcNow()), replacement.Token));
        }
        catch (AuthorizationDeniedException error) { return Results.Problem(statusCode: 403, title: "permission_denied", detail: error.Message); }
        catch (KeyNotFoundException error) { return Results.Problem(statusCode: 404, title: "pat_not_found", detail: error.Message); }
        catch (ArgumentException error) { return Results.Problem(statusCode: 400, title: "pat_validation_failed", detail: error.Message); }
        catch (InvalidOperationException error) { return Results.Problem(statusCode: 409, title: "pat_conflict", detail: error.Message); }
    }

    private static Agentstration.Identity.Contracts.IdentityConsoleContextResponse ToResponse(ConsoleContextView view) =>
        new(
            view.Context,
            view.SelectedScopeRef.Value,
            view.SelectedKind,
            view.UserDisplayName,
            view.TenantName,
            view.TenantDisplayName,
            view.WorkspaceName,
            view.WorkspaceDisplayName,
            view.Permissions,
            view.AvailableWorkspaces.Select(workspace => new Agentstration.Identity.Contracts.IdentityConsoleWorkspaceResponse(
                workspace.Id,
                workspace.TenantId,
                workspace.TenantName,
                workspace.TenantDisplayName,
                workspace.Name,
                workspace.DisplayName,
                workspace.Status,
                workspace.Permissions)).ToArray(),
            view.AvailableContexts.Select(context => new IdentityConsoleContextOptionResponse(
                context.ScopeRef.Value,
                context.Kind,
                context.TenantId,
                context.TenantName,
                context.TenantDisplayName,
                context.WorkspaceId,
                context.WorkspaceName,
                context.DisplayName)).ToArray());

    private static Agentstration.Identity.Contracts.OrganizationAdministrationResponse ToResponse(TenantAdministrationView view) =>
        new(view.Tenant, view.Workspaces, view.Members.Select(ToResponse).ToArray());

    private static Agentstration.Identity.Contracts.OrganizationMemberResponse ToResponse(MemberAdministrationView view) =>
        new(
            view.Principal,
            view.Membership,
            view.ExternalIdentities,
            view.Roles.Select(role => new Agentstration.Identity.Contracts.AssignedRoleResponse(role.Role, role.Scope)).ToArray());

    private static Agentstration.Identity.Contracts.WorkspaceMemberResponse ToResponse(WorkspaceMemberView view) =>
        new(view.Principal, view.Membership, view.Role, view.Inherited);

    private static Agentstration.Identity.Contracts.PlatformAdministratorResponse ToResponse(PlatformAdministratorView view) =>
        new(view.Principal, view.Grant);

    private static async Task<IResult> GetAdministrationCapabilitiesAsync(
        ICurrentRequestContext requestContext,
        IPlatformAuthorizationService platformAuthorization,
        IOptions<AgentstrationApiOptions> options,
        CancellationToken cancellationToken)
    {
        var context = requestContext.Current;
        return Results.Ok(new Agentstration.Identity.Contracts.IdentityAdministrationCapabilitiesResponse(
            context.PrincipalId,
            context.WorkspaceId,
            await platformAuthorization.IsPlatformAdministratorAsync(context.PrincipalId, cancellationToken),
            Agentstration.Web.Configuration.ApiAuthenticationOptions.SupportsLocalAccounts(options.Value.Authentication.Mode)));
    }

    private static async Task<IResult> CreatePersonalAccessTokenAsync(
        CreatePersonalAccessTokenRequest request,
        PersonalAccessTokenService service,
        TimeProvider timeProvider,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        try
        {
            var created = await service.CreateAsync(
                new(request.Name, request.WorkspaceId, request.Permissions, request.ExpiresAt) { ScopeRef = request.ScopeRef },
                cancellationToken);
            response.Headers.CacheControl = "no-store";
            return Results.Created(
                $"/api/identity/pat/{created.Metadata.Id:D}",
                new CreatedPersonalAccessTokenResponse(ToResponse(created.Metadata, timeProvider.GetUtcNow()), created.Token));
        }
        catch (AuthorizationDeniedException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "permission_denied", detail: exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["pat"] = [exception.Message] });
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
    }

    private static async Task<IResult> RevokePersonalAccessTokenAsync(
        Guid tokenId,
        PersonalAccessTokenService service,
        CancellationToken cancellationToken) =>
        await service.RevokeCurrentAsync(tokenId, cancellationToken) ? Results.NoContent() : Results.NotFound();

    private static async Task<IResult> RevokeAllPersonalAccessTokensAsync(
        PersonalAccessTokenService service,
        CancellationToken cancellationToken) =>
        Results.Ok(new { revoked = await service.RevokeAllCurrentAsync(cancellationToken) });

    private static async Task<IResult> ListPrincipalPersonalAccessTokensAsync(
        Guid principalId,
        PersonalAccessTokenService service,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        try
        {
            var now = timeProvider.GetUtcNow();
            return Results.Ok((await service.ListAsPlatformAdministratorAsync(principalId, cancellationToken))
                .Select(token => ToResponse(token, now)));
        }
        catch (ArgumentException exception) { return Results.NotFound(new { error = exception.Message }); }
    }

    private static async Task<IResult> RevokePrincipalPersonalAccessTokenAsync(
        Guid principalId,
        Guid tokenId,
        PersonalAccessTokenService service,
        CancellationToken cancellationToken) =>
        await service.RevokeAsPlatformAdministratorAsync(principalId, tokenId, cancellationToken)
            ? Results.NoContent()
            : Results.NotFound();

    private static async Task<IResult> RevokeAllPrincipalPersonalAccessTokensAsync(
        Guid principalId,
        PersonalAccessTokenService service,
        CancellationToken cancellationToken) =>
        Results.Ok(new { revoked = await service.RevokeAllAsPlatformAdministratorAsync(principalId, cancellationToken) });

    private static PersonalAccessTokenResponse ToResponse(PersonalAccessToken token, DateTimeOffset now) =>
        new(
            token.Id,
            token.Scope.Kind == ResourceScopeKind.Workspace ? token.WorkspaceId : null,
            token.Name,
            token.TokenPrefix,
            token.Permissions,
            token.CreatedAt,
            token.ExpiresAt,
            token.LastUsedAt,
            token.RevokedAt,
            token.RevokedAt is not null ? "Revoked" : token.ExpiresAt <= now ? "Expired" : "Active")
        { ScopeRef = token.Scope, ParentTokenId = token.ParentTokenId, BootstrapManaged = token.BootstrapManaged };

    private static async Task<IResult> GetPreferencesAsync(
        HttpContext context,
        PrincipalPreferencesService service,
        CancellationToken cancellationToken)
    {
        var principalId = context.Features.Get<ResolvedPrincipalFeature>()?.PrincipalId;
        if (principalId is null) return Results.Forbid();
        return Results.Ok(ToResponse(await service.GetAsync(principalId.Value, cancellationToken)));
    }

    private static async Task<IResult> UpdatePreferencesAsync(
        UpdatePrincipalPreferencesRequest request,
        HttpContext context,
        PrincipalPreferencesService service,
        IOptions<RequestLocalizationOptions> localizationOptions,
        CancellationToken cancellationToken)
    {
        var principalId = context.Features.Get<ResolvedPrincipalFeature>()?.PrincipalId;
        if (principalId is null) return Results.Forbid();
        if (!string.IsNullOrWhiteSpace(request.Language)
            && !(localizationOptions.Value.SupportedCultures ?? []).Any(culture =>
                string.Equals(culture.Name, request.Language, StringComparison.OrdinalIgnoreCase)))
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["language"] = ["Language must be one of the supported cultures."]
            });
        try
        {
            return Results.Ok(ToResponse(await service.UpdateAsync(principalId.Value, request.Theme, request.Language, cancellationToken)));
        }
        catch (ArgumentException exception)
        {
            var field = string.Equals(exception.ParamName, "language", StringComparison.Ordinal) ? "language" : "theme";
            return Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [exception.Message] });
        }
    }

    private static PrincipalPreferencesResponse ToResponse(PrincipalPreferences preferences) =>
        new(preferences.Theme.ToString(), preferences.Language, preferences.UpdatedAt);

    private static async Task<IResult> GetWorkspaceAsync(
        Guid workspaceId,
        IIdentityStore store,
        Microsoft.AspNetCore.Authorization.IAuthorizationService authorization,
        HttpContext httpContext,
        CancellationToken cancellationToken)
    {
        var workspace = await store.GetWorkspaceAsync(workspaceId, cancellationToken);
        if (workspace is null) return Results.NotFound();
        var decision = await authorization.AuthorizeAsync(httpContext.User, workspace, AgentstrationPolicies.WorkspaceReader);
        return decision.Succeeded ? Results.Ok(workspace) : Results.Forbid();
    }

    private static async Task<IResult> SelectWorkspaceAsync(
        SelectWorkspaceRequest request,
        IdentityExperienceService service,
        HttpContext context,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var principalId = context.Features.Get<ResolvedPrincipalFeature>()?.PrincipalId;
        if (principalId is null) return Results.Forbid();
        try
        {
            var selected = await service.ValidateWorkspaceSelectionAsync(principalId.Value, request.WorkspaceId, cancellationToken);
            response.Cookies.Append(RequestContextMiddleware.WorkspaceCookie, selected.WorkspaceId.ToString("D"), new CookieOptions
            {
                HttpOnly = true,
                IsEssential = true,
                Path = "/",
                SameSite = SameSiteMode.Strict,
                Secure = httpRequest.IsHttps,
                MaxAge = TimeSpan.FromDays(30)
            });
            return Results.Ok(selected);
        }
        catch (AuthorizationDeniedException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "workspace_access_denied", detail: exception.Message);
        }
    }

    private static async Task<IResult> SelectConsoleContextAsync(
        Agentstration.Identity.Contracts.SelectConsoleContextRequest request,
        IdentityExperienceService service,
        HttpContext context,
        CancellationToken cancellationToken)
    {
        var principalId = context.Features.Get<ResolvedPrincipalFeature>()?.PrincipalId;
        if (principalId is null) return Results.Forbid();
        try
        {
            var scopeRef = ResourceScopeRef.Parse(request.ScopeRef);
            var selected = await service.ValidateConsoleContextSelectionAsync(
                principalId.Value, scopeRef, cancellationToken);
            return Results.Ok(new SelectConsoleContextResponse(
                scopeRef.Value,
                selected.Kind,
                selected.OperationalContext.WorkspaceId));
        }
        catch (Exception exception) when (exception is ArgumentException or AuthorizationDeniedException)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden,
                title: "console_context_access_denied", detail: exception.Message);
        }
    }

    private static async Task<IResult> CreateTenantAsync(
        CreateTenantRequest request, IdentityAdministrationService service, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await service.CreateTenantAsync(request.Name, request.DisplayName, cancellationToken);
            return Results.Created($"/api/identity/organization/structure", tenant);
        }
        catch (AuthorizationDeniedException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "permission_denied", detail: exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "tenant_invalid", detail: exception.Message);
        }
        catch (ResourceConcurrencyException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "tenant_conflict", detail: exception.Message);
        }
    }

    private static async Task<IResult> CreateTenantWorkspaceAsync(
        CreateTenantWorkspaceRequest request, IdentityAdministrationService service, CancellationToken cancellationToken)
    {
        try
        {
            var workspace = await service.CreateWorkspaceAsync(request.TenantId, request.Name, request.DisplayName, cancellationToken);
            return Results.Created($"/api/identity/workspaces/{workspace.Id:D}", workspace);
        }
        catch (AuthorizationDeniedException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "permission_denied", detail: exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "workspace_invalid", detail: exception.Message);
        }
        catch (ResourceConcurrencyException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "workspace_conflict", detail: exception.Message);
        }
    }

    private static async Task<IResult> CreateWorkspaceAsync(
        CreateWorkspaceRequest request,
        IdentityAdministrationService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var workspace = await service.CreateWorkspaceAsync(request.Name, request.DisplayName, cancellationToken);
            return Results.Created($"/api/identity/workspaces/{workspace.Id:D}", workspace);
        }
        catch (AuthorizationDeniedException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "permission_denied", detail: exception.Message);
        }
        catch (ArgumentException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "workspace_invalid", detail: exception.Message);
        }
        catch (ResourceConcurrencyException exception)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "workspace_conflict", detail: exception.Message);
        }
    }

    private static async Task<IResult> ListWorkspaceMembershipsAsync(
        Guid workspaceId,
        WorkspaceMembershipAdministrationService service,
        CancellationToken cancellationToken) =>
        Results.Ok((await service.ListAsync(workspaceId, cancellationToken)).Select(ToResponse).ToArray());

    private static async Task<IResult> SetWorkspaceMembershipAsync(
        Guid workspaceId,
        Guid principalId,
        SetWorkspaceMembershipRequest request,
        WorkspaceMembershipAdministrationService service,
        CancellationToken cancellationToken)
    {
        try { return Results.Ok(ToResponse(await service.SetAsync(workspaceId, principalId, request.Role, cancellationToken))); }
        catch (ArgumentException exception) { return Results.ValidationProblem(new Dictionary<string, string[]> { ["membership"] = [exception.Message] }); }
        catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
    }

    private static async Task<IResult> RemoveWorkspaceMembershipAsync(
        Guid workspaceId,
        Guid principalId,
        WorkspaceMembershipAdministrationService service,
        CancellationToken cancellationToken)
    {
        try
        {
            await service.RemoveAsync(workspaceId, principalId, cancellationToken);
            return Results.NoContent();
        }
        catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
    }

    private static async Task<IResult> GrantPlatformAdministratorAsync(
        Guid principalId,
        PlatformAdministratorAdministrationService service,
        CancellationToken cancellationToken)
    {
        try { return Results.Ok(ToResponse(await service.GrantAsync(principalId, cancellationToken))); }
        catch (AuthorizationDeniedException exception) { return Results.Problem(statusCode: 403, title: "authorization_denied", detail: exception.Message); }
        catch (ArgumentException exception) { return Results.NotFound(new { error = exception.Message }); }
        catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
    }

    private static async Task<IResult> RevokePlatformAdministratorAsync(
        Guid principalId,
        PlatformAdministratorAdministrationService service,
        CancellationToken cancellationToken)
    {
        try
        {
            await service.RevokeAsync(principalId, cancellationToken);
            return Results.NoContent();
        }
        catch (AuthorizationDeniedException exception) { return Results.Problem(statusCode: 403, title: "authorization_denied", detail: exception.Message); }
        catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
    }

    private static async Task<IResult> GetInstancePrincipalAdministrationAsync(
        Guid principalId,
        PlatformAdministratorAdministrationService service,
        CancellationToken cancellationToken)
    {
        try { return Results.Ok(await service.GetPrincipalAsync(principalId, cancellationToken)); }
        catch (AuthorizationDeniedException exception) { return Results.Problem(statusCode: 403, title: "authorization_denied", detail: exception.Message); }
        catch (ArgumentException exception) { return Results.Problem(statusCode: 404, title: "principal_not_found", detail: exception.Message); }
    }

    private static async Task<IResult> ListExternalIdentitiesAsync(
        Guid principalId,
        ExternalIdentityAdministrationService service,
        CancellationToken cancellationToken)
    {
        try { return Results.Ok(await service.ListAsync(principalId, cancellationToken)); }
        catch (ArgumentException exception) { return Results.NotFound(new { error = exception.Message }); }
    }

    private static async Task<IResult> LinkExternalIdentityAsync(
        Guid principalId,
        Agentstration.Identity.Contracts.LinkExternalIdentityRequest request,
        ExternalIdentityAdministrationService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var identity = await service.LinkAsync(principalId, request.Issuer, request.Subject, cancellationToken);
            return Results.Ok(identity);
        }
        catch (AuthorizationDeniedException exception) { return Results.Problem(statusCode: 403, title: "authorization_denied", detail: exception.Message); }
        catch (ArgumentException exception) when (exception.ParamName == "principalId")
        {
            return Results.NotFound(new { error = exception.Message });
        }
        catch (ArgumentException exception)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [exception.ParamName ?? "identity"] = [exception.Message] });
        }
        catch (Exception exception) when (exception is InvalidOperationException or ResourceConcurrencyException)
        {
            return Results.Conflict(new { error = exception.Message });
        }
    }

    private static async Task<IResult> UnlinkExternalIdentityAsync(
        Guid principalId,
        Guid externalIdentityId,
        ExternalIdentityAdministrationService service,
        CancellationToken cancellationToken)
    {
        try
        {
            await service.UnlinkAsync(principalId, externalIdentityId, cancellationToken);
            return Results.NoContent();
        }
        catch (AuthorizationDeniedException exception) { return Results.Problem(statusCode: 403, title: "authorization_denied", detail: exception.Message); }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException)
        {
            return Results.NotFound(new { error = exception.Message });
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
    }
}

public sealed record SelectWorkspaceRequest(Guid WorkspaceId);
public sealed record CreateWorkspaceRequest(string Name, string DisplayName);
public sealed record SetWorkspaceMembershipRequest(string Role);
public sealed record UpdatePrincipalPreferencesRequest(string Theme, string? Language = null);
public sealed record PrincipalPreferencesResponse(string Theme, string? Language, DateTimeOffset UpdatedAt);
public sealed record CreatePersonalAccessTokenRequest(
    string Name,
    Guid WorkspaceId,
    IReadOnlyCollection<string> Permissions,
    DateTimeOffset ExpiresAt)
{
    public ResourceScopeRef? ScopeRef { get; init; }
}
public sealed record PersonalAccessTokenResponse(
    Guid Id,
    Guid? WorkspaceId,
    string Name,
    string TokenPrefix,
    IReadOnlyCollection<string> Permissions,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset? RevokedAt,
    string Status)
{
    public ResourceScopeRef? ScopeRef { get; init; }
    public Guid? ParentTokenId { get; init; }
    public bool BootstrapManaged { get; init; }
}
public sealed record CreatedPersonalAccessTokenResponse(PersonalAccessTokenResponse Metadata, string Token);
