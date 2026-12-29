using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;

namespace Agentstration.Web.Api.Runtime;

internal static class RuntimeHttp
{
    public static RuntimeRunScope CurrentScope(ICurrentRequestContext context, ResourceScopeRef? requestedScopeRef = null)
    {
        var current = context.Current;
        var logicalCurrent = context.AccessMode switch
        {
            ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
            ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.TenantId),
            _ => ResourceScopeRef.Workspace(current.WorkspaceId)
        };
        var physicalCurrent = current.WorkspaceId == Guid.Empty
            ? logicalCurrent
            : ResourceScopeRef.Workspace(current.WorkspaceId);
        var requested = requestedScopeRef ?? logicalCurrent;
        if (requested != logicalCurrent && requested != physicalCurrent)
            throw new RuntimeRunValidationException("execution_scope_not_authorized",
                "The requested execution scope is not the current Instance, Tenant, or Workspace context.");
        if (current.WorkspaceId != Guid.Empty)
            return RuntimeRunScope.Workspace(current.TenantId, new WorkspaceId(current.WorkspaceId), current.PrincipalId) with
            {
                LogicalScopeRef = logicalCurrent == physicalCurrent ? null : logicalCurrent,
                Delegation = current.Restriction?.ToExecutionEvidence()
            };
        return requested.Kind switch
        {
            ResourceScopeKind.Instance => RuntimeRunScope.Instance(current.PrincipalId),
            ResourceScopeKind.Tenant => RuntimeRunScope.Tenant(current.TenantId, current.PrincipalId),
            _ => throw new RuntimeRunValidationException("execution_scope_not_authorized",
                "The requested execution scope is not the current Instance, Tenant, or Workspace context.")
        };
    }

    public static ResourceScopeRef RequestedScope(ICurrentRequestContext context, string? scopeRef) =>
        CurrentScope(context, string.IsNullOrWhiteSpace(scopeRef) ? null : ResourceScopeRef.Parse(scopeRef)).ScopeRef;

    public static async Task<IResult> ExecuteAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (ModelInputOverrideException exception)
        {
            return Results.Problem(statusCode: exception.Code == "model_input_override_denied" ? 403 : 400,
                title: exception.Code, detail: exception.Message,
                extensions: new Dictionary<string, object?> { ["code"] = exception.Code });
        }
        catch (RuntimeRunNotFoundException exception) { return Results.Problem(statusCode: 404, title: "run_not_found", detail: exception.Message); }
        catch (RuntimeRunNotTerminalException exception) { return Results.Problem(statusCode: 409, title: "run_not_terminal", detail: exception.Message); }
        catch (RuntimeRunConcurrencyException exception) { return Results.Problem(statusCode: 412, title: "precondition_failed", detail: exception.Message); }
        catch (RuntimeRunValidationException exception) { return Results.Problem(statusCode: 400, title: exception.Code, detail: exception.Message); }
        catch (ResourceNotFoundException exception) { return Results.Problem(statusCode: 404, title: "resource_not_found", detail: exception.Message); }
        catch (ResourceConcurrencyException exception) { return Results.Problem(statusCode: 409, title: "resource_version_conflict", detail: exception.Message); }
        catch (ArgumentException exception) { return Results.Problem(statusCode: 400, title: "validation_failed", detail: exception.Message); }
        catch (InvalidOperationException exception) { return Results.Problem(statusCode: 409, title: "operation_conflict", detail: exception.Message); }
    }

    public static IResult RunResult(StoredRuntimeRun stored, HttpResponse response, int statusCode)
    {
        response.Headers.ETag = stored.ETag;
        return Results.Json(stored.Value, statusCode: statusCode);
    }

    public static void RequireApiVersion(HttpRequest request)
    {
        if (request.Query.TryGetValue("api-version", out var version)
            && !string.Equals(version, ResourceApiVersions.CoreV1, StringComparison.Ordinal))
            throw new RuntimeRunValidationException("api_version_not_supported", $"Only api-version={ResourceApiVersions.CoreV1} is supported.");
    }
}
