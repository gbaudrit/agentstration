using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Web.Security;

namespace Agentstration.Web.Api.Runtime;

internal sealed class RuntimeToolInputsEndpoint : IRuntimeEndpoint
{
    public static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/{runId}/inputs", ListAsync).RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        group.MapPost("/{runId}/inputs/{inputId:guid}/response", RespondAsync).RequireAuthorization(AgentstrationPolicies.ScopedOperation);
    }

    private static Task<IResult> ListAsync(string runId, string? scopeRef, RuntimeRunService runs,
        RuntimeWorkerAssignmentService assignments, ICurrentRequestContext requestContext, CancellationToken cancellationToken) =>
        RuntimeHttp.ExecuteAsync(async () =>
        {
            var scope = RuntimeHttp.CurrentScope(requestContext, string.IsNullOrWhiteSpace(scopeRef) ? null : ResourceScopeRef.Parse(scopeRef));
            await runs.AuthorizeToolInputAsync(scope, runId, respond: false, cancellationToken);
            return Results.Ok(await assignments.ListToolInputsAsync(scope.ScopeRef, runId, cancellationToken));
        });

    private static Task<IResult> RespondAsync(string runId, Guid inputId, string? scopeRef, ToolInputResponse body,
        RuntimeRunService runs, RuntimeWorkerAssignmentService assignments, ICurrentRequestContext requestContext,
        CancellationToken cancellationToken) => RuntimeHttp.ExecuteAsync(async () =>
        {
            if (body.Value is not { } approved)
                throw new RuntimeRunValidationException("tool_approval_invalid", "The Tool approval requires a boolean response.");
            var scope = RuntimeHttp.CurrentScope(requestContext, string.IsNullOrWhiteSpace(scopeRef) ? null : ResourceScopeRef.Parse(scopeRef));
            await runs.AuthorizeToolInputAsync(scope, runId, respond: true, cancellationToken);
            var input = await assignments.RespondToToolInputAsync(scope.ScopeRef, runId, inputId, scope.PrincipalId, approved,
                cancellationToken, scope.DelegatingCredentialId);
            return Results.Accepted($"/api/runtime/runs/{runId}", input);
        });

    internal sealed record ToolInputResponse(bool? Value);
}
