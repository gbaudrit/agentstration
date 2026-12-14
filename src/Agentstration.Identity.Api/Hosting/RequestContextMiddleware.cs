using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Web.Security;

namespace Agentstration.Web.Hosting;

public sealed class RequestContextMiddleware(RequestDelegate next)
{
    public const string WorkspaceCookie = "agentstration.workspace";
    public const string ConsoleContextCookie = "agentstration.context";
    public const string ConsoleContextHeader = "X-Agentstration-Context";

    public async Task InvokeAsync(
        HttpContext httpContext,
        ICurrentRequestContext current,
        IRequestContextScopeFactory scopeFactory,
        IdentityExperienceService experience)
    {
        if (current.SignedDelegationScope is { } signedScope)
        {
            if (TryGetConsoleScope(httpContext.Request, out var selectedScope)
                && (!ResourceScopeRef.TryParse(selectedScope, out var requestedScope) || requestedScope != signedScope))
                await DenySelectionAsync(httpContext);
            else
                await next(httpContext);
            return;
        }

        if (!current.IsInitialized)
        {
            await next(httpContext);
            return;
        }

        if (current.CredentialRestriction is { } restriction)
        {
            // A presentation selector cannot replace the context established by credential validation.
            if (TryGetConsoleScope(httpContext.Request, out var selectedScope)
                && (!ResourceScopeRef.TryParse(selectedScope, out var requestedScope)
                    || requestedScope != restriction.Scope)
                || !HasExplicitConsoleScope(httpContext.Request)
                && httpContext.Request.Cookies.TryGetValue(WorkspaceCookie, out var restrictedCookie)
                && Guid.TryParse(restrictedCookie, out var cookieWorkspace)
                && cookieWorkspace != restriction.WorkspaceId)
            {
                await DenySelectionAsync(httpContext);
                return;
            }

            await next(httpContext);
            return;
        }

        IDisposable? workspaceScope = null;
        try
        {
            if (!HasExplicitConsoleScope(httpContext.Request)
                && httpContext.Request.Cookies.TryGetValue(WorkspaceCookie, out var rawWorkspace)
                && Guid.TryParse(rawWorkspace, out var workspaceId)
                && workspaceId != current.Current.WorkspaceId)
            {
                var selectedWorkspace = await experience.ValidateWorkspaceSelectionAsync(
                    workspaceId, httpContext.RequestAborted);
                workspaceScope = scopeFactory.Push(selectedWorkspace);
            }

            if (httpContext.Request.Path.StartsWithSegments("/api/identity/context")
                || httpContext.Request.Path.StartsWithSegments("/bff/identity/context")
                || !TryGetConsoleScope(httpContext.Request, out var rawScopeRef))
            {
                await next(httpContext);
                return;
            }

            var principalId = httpContext.Features.Get<ResolvedPrincipalFeature>()?.PrincipalId;
            if (principalId is null)
            {
                await next(httpContext);
                return;
            }
            ConsoleContextSelection selection;
            ResourceScopeRef scopeRef;
            try
            {
                scopeRef = ResourceScopeRef.Parse(rawScopeRef);
                selection = await experience.ValidateConsoleContextSelectionAsync(
                    principalId.Value, scopeRef, httpContext.RequestAborted);
            }
            catch (Exception exception) when (exception is AuthorizationDeniedException or ArgumentException or FormatException)
            {
                await DenySelectionAsync(httpContext);
                return;
            }

            using var consoleScope = selection.Kind switch
            {
                IdentityConsoleContextKind.Instance => scopeFactory.PushInstance(selection.OperationalContext),
                IdentityConsoleContextKind.Tenant => scopeFactory.PushTenantAdministration(selection.OperationalContext),
                IdentityConsoleContextKind.Workspace => scopeFactory.Push(selection.OperationalContext),
                _ => throw new InvalidOperationException("Unsupported Console context kind.")
            };
            await next(httpContext);
        }
        finally
        {
            workspaceScope?.Dispose();
        }
    }

    private static Task DenySelectionAsync(HttpContext context) => Results.Problem(
        statusCode: StatusCodes.Status403Forbidden,
        title: "console_context_access_denied",
        detail: "The requested Console context is invalid or unavailable.").ExecuteAsync(context);

    internal static bool TryGetConsoleScope(HttpRequest request, out string scopeRef)
    {
        scopeRef = request.Headers[ConsoleContextHeader].FirstOrDefault() ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(scopeRef)) return true;
        scopeRef = request.Query["context"].FirstOrDefault() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(scopeRef);
    }

    internal static bool HasExplicitConsoleScope(HttpRequest request) =>
        !string.IsNullOrWhiteSpace(request.Headers[ConsoleContextHeader].FirstOrDefault())
        || !string.IsNullOrWhiteSpace(request.Query["context"].FirstOrDefault());
}
