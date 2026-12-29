using System.Text.Json;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Agentstration.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Agentstration.Runtime.Api.Api;

internal static class RuntimeReferenceEndpoints
{
    internal static void MapRuntimeReferenceEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost(RuntimeReferenceTransport.RegisterPath, RegisterAsync)
            .RequireAuthorization(AgentstrationPolicies.AwpWorker)
            .WithMetadata(new RequestSizeLimitAttribute(RuntimeReferenceTransport.MaximumBodyBytes))
            .ExcludeFromDescription();
        endpoints.MapPost(RuntimeReferenceTransport.ResolvePath, ResolveAsync)
            .AllowAnonymous()
            .WithMetadata(new RequestSizeLimitAttribute(RuntimeReferenceTransport.MaximumBodyBytes))
            .ExcludeFromDescription();
    }

    private static async Task<IResult> ResolveAsync(HttpContext context, RuntimeReferenceResolutionProof proofs,
        IRuntimeWorkerAssignmentStore assignments, IRuntimeRunStore runs,
        IRuntimeRunExecutionScope runtimeScopes, IRuntimeFlowReferenceReadAuthorization flowReads,
        RuntimeReferenceRegistry registry, IOptionsMonitor<RuntimeReferenceTransportOptions> options,
        TimeProvider time, CancellationToken cancellationToken)
    {
        if (!IsInternalListener(context, options.CurrentValue)) return Results.NotFound();
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.Headers.TryGetValue(RuntimeReferenceResolutionProof.HeaderName, out var proof) || proof.Count != 1)
            return Problem(StatusCodes.Status401Unauthorized, "reference_authentication_required");
        if (!context.Request.HasJsonContentType())
            return Problem(StatusCodes.Status415UnsupportedMediaType, "reference_request_invalid");
        if (context.Request.ContentLength > RuntimeReferenceTransport.MaximumBodyBytes)
            return Problem(StatusCodes.Status413PayloadTooLarge, "reference_limit");

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(options.CurrentValue.TimeoutSeconds), time);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
        var token = deadline.Token;
        try
        {
            var request = await context.Request.ReadFromJsonAsync<RuntimeReferenceResolutionRequest>(token);
            if (request is null || request.Scope == default || request.RecipientId == Guid.Empty || !Enum.IsDefined(request.TargetKind)
                || string.IsNullOrWhiteSpace(request.RootRunId) || request.RootRunId.Length > 256
                || request.References is not { Count: > 0 and <= RuntimeReferenceTransport.MaximumBatchSize }
                || request.References.Any(item => item is null || item.Handle is null || item.Handle.Length > 512
                    || item.Field is null || item.Field.Length > 512))
                return Problem(StatusCodes.Status400BadRequest, "reference_request_invalid");
            if (!proofs.IsValid(request, proof[0]))
                return Problem(StatusCodes.Status401Unauthorized, "reference_authentication_required");

            var assigned = await assignments.GetByTargetExactAsync(request.Scope, request.TargetKind, request.RootRunId, token);
            if (assigned is not { Value.CancellationRequestedAt: null, Value.State: not RuntimeAssignmentState.Cancelled })
                return Problem(StatusCodes.Status404NotFound, "reference_unavailable");
            var run = new RuntimeReferenceRun(request.Scope, request.RootRunId, assigned.Value.Id,
                request.RecipientId, assigned.Value.TransientPayloads);
            var results = new List<RuntimeReferenceResolutionResult>(request.References.Count);
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var item in request.References)
            {
                token.ThrowIfCancellationRequested();
                string? value = null;
                if (ParseLookup(item.Handle) is { } reference && await AuthorizeReadAsync() is { } enter)
                {
                    if (reference.Kind == RuntimeReferenceKind.Document)
                    {
                        // Each document disclosure reopens its exact publication under the
                        // recipient's current grants. A repeat cannot reuse a previous disclosure.
                        using var recipient = enter();
                        value = await registry.ResolveDocumentAsync(run, reference.Text, request.RecipientId, null, token);
                    }
                    else if (!values.TryGetValue(item.Handle, out value))
                    {
                        value = await registry.ResolveAsync(run, reference.Text, token);
                        values.Add(item.Handle, value);
                    }
                }
                results.Add(new(value, value is null ? "reference_unavailable" : null));
            }

            return Results.Ok(new RuntimeReferenceResolutionResponse(results));

            async Task<Func<IDisposable>?> AuthorizeReadAsync()
            {
                if (request.TargetKind == RuntimeAssignmentTargetKind.FlowRun)
                    return await flowReads.AuthorizeAsync(request.Scope, request.RootRunId, request.RecipientId, token);
                var stored = await runs.GetExactAsync(request.Scope, request.RootRunId, token);
                if (stored?.Value.Scope is not { } scope || scope.ScopeRef != request.Scope
                    || scope.PrincipalId != request.RecipientId || stored.Value.Status.State == RuntimeRunState.Cancelled)
                    return null;
                var reader = scope with { Delegation = stored.Value.Properties.VerifiedOrigin?.Delegation };
                await runtimeScopes.ValidateReadAsync(reader, token);
                return () => runtimeScopes.Enter(reader);
            }
        }
        catch (Exception exception) when (exception is RuntimeRunValidationException or RuntimeGovernedOperationException)
        {
            return Problem(StatusCodes.Status403Forbidden, "reference_unavailable");
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException)
        {
            return Problem(StatusCodes.Status400BadRequest, "reference_request_invalid");
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Problem(StatusCodes.Status504GatewayTimeout, "reference_deadline_exceeded");
        }
    }

    private static RuntimeReferenceFragment? ParseLookup(string handle)
    {
        if (!handle.StartsWith("[[", StringComparison.Ordinal)) return null;
        try
        {
            return new RuntimeReferenceStream().Read(handle, final: true) is
                [{ Kind: RuntimeReferenceKind.Document or RuntimeReferenceKind.Value } marker] ? marker : null;
        }
        catch (RuntimeGovernedOperationException exception) when (exception.Code == "invalid_reference_marker")
        {
            return null;
        }
    }

    private static async Task<IResult> RegisterAsync(HttpContext context, RuntimeWorkerDispatchService dispatch,
        RuntimeWorkerExecutionService execution, RuntimeReferenceRegistry registry, IRuntimeReferencePolicies policies,
        IOptionsMonitor<RuntimeReferenceTransportOptions> options, TimeProvider time, CancellationToken cancellationToken)
    {
        if (!IsInternalListener(context, options.CurrentValue)) return Results.NotFound();
        context.Response.Headers.CacheControl = "no-store";
        if (!AwpWorkerAuthentication.TryGetIdentity(context.User, out var identity))
            return Problem(StatusCodes.Status401Unauthorized, "reference_authentication_required");
        if (!context.Request.HasJsonContentType())
            return Problem(StatusCodes.Status415UnsupportedMediaType, "reference_request_invalid");
        if (context.Request.ContentLength > RuntimeReferenceTransport.MaximumBodyBytes)
            return Problem(StatusCodes.Status413PayloadTooLarge, "reference_limit");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(options.CurrentValue.TimeoutSeconds), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var token = linked.Token;
        try
        {
            var request = await ReadRequestAsync(context.Request, token);
            if (request?.Ownership is not { ScopeRef: { } scope } proof
                || !ScopeMatches(scope, proof.WorkspaceId, request.TenantId)
                || proof.AssignmentId.Value == Guid.Empty || proof.AttemptId.Value == Guid.Empty
                || proof.FencingGeneration < 1 || string.IsNullOrWhiteSpace(proof.OwnershipToken) || proof.OwnershipToken.Length > 128
                || request.Values is not { Count: > 0 and <= RuntimeReferenceTransport.MaximumBatchSize }
                || request.Values.Any(item => item is null || item.Value is null || item.Location is null || !Enum.IsDefined(item.Origin))
                || string.IsNullOrWhiteSpace(request.RunId) || request.RunId.Length > 256)
                return Problem(StatusCodes.Status400BadRequest, "reference_request_invalid");
            if (proof.WorkerId.Value != identity.WorkerId || proof.WorkerSessionId.Value != identity.WorkerSessionId)
                return Problem(StatusCodes.Status403Forbidden, "reference_assignment_mismatch");
            _ = dispatch.Touch(proof.WorkerId, proof.WorkerSessionId);
            var handles = await execution.RegisterReferencesAsync(proof, request.TenantId, request.RunId,
                request.Values.Select(item => new RuntimeReferenceValue(item.Origin.ToString(), item.Location, item.Value)).ToArray(),
                registry, policies, token);
            return Results.Ok(new RuntimeReferenceRegistrationResponse(handles));
        }
        catch (RuntimeAssignmentException exception)
        {
            return exception.Code switch
            {
                RuntimeAssignmentErrorCodes.RunDeadlineExpired => Problem(StatusCodes.Status408RequestTimeout, exception.Code),
                RuntimeAssignmentErrorCodes.LeaseExpired or RuntimeAssignmentErrorCodes.LeaseTooShort
                    or RuntimeAssignmentErrorCodes.FencingRejected or RuntimeAssignmentErrorCodes.CancellationRequested =>
                    Problem(StatusCodes.Status409Conflict, exception.Code),
                _ => Problem(StatusCodes.Status403Forbidden, "reference_assignment_mismatch")
            };
        }
        catch (Exception exception) when (exception is RuntimeWorkerDispatchException or RuntimeExecutionMaterialException
            or RuntimeRunValidationException or ReferencePolicyException)
        {
            return Problem(StatusCodes.Status403Forbidden, "reference_assignment_unavailable");
        }
        catch (RuntimeGovernedOperationException exception)
        {
            return exception.Code switch
            {
                "reference_registry_busy" => Problem(StatusCodes.Status503ServiceUnavailable, "reference_registry_busy"),
                "reference_limit" => Problem(StatusCodes.Status422UnprocessableEntity, "reference_limit"),
                "reference_issuance_disabled" => Problem(StatusCodes.Status409Conflict, "reference_issuance_disabled"),
                _ => Problem(StatusCodes.Status403Forbidden, "reference_unavailable")
            };
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return Problem(StatusCodes.Status504GatewayTimeout, "reference_deadline_exceeded");
        }
    }

    private static async Task<RuntimeReferenceRegistrationRequest?> ReadRequestAsync(HttpRequest request, CancellationToken token)
    {
        try { return await request.ReadFromJsonAsync<RuntimeReferenceRegistrationRequest>(token); }
        catch (Exception exception) when (exception is JsonException or FormatException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool IsInternalListener(HttpContext context, RuntimeReferenceTransportOptions options) =>
        options.InternalPort is { } port && port == context.Connection.LocalPort;

    private static bool ScopeMatches(ResourceScopeRef scope, WorkspaceId workspace, Guid tenant) => scope.Kind switch
    {
        ResourceScopeKind.Instance => workspace.Value == Guid.Empty && tenant == Guid.Empty,
        ResourceScopeKind.Tenant => workspace.Value == Guid.Empty && scope.TargetId == tenant,
        ResourceScopeKind.Workspace => workspace.Value != Guid.Empty && scope.TargetId == workspace.Value && tenant != Guid.Empty,
        _ => false
    };

    private static IResult Problem(int status, string code) =>
        Results.Problem(statusCode: status, title: code, extensions: new Dictionary<string, object?> { ["code"] = code });
}
