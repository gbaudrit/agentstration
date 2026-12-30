using System.Text.Json;
using Agentstration.Identity.Contracts;
using Microsoft.AspNetCore.Http.Features;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Security.Contracts;
using Agentstration.Web.Security;

namespace Agentstration.Runtime.Api.Api;

internal static class RuntimeReferencePolicyEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/runtime/reference-policies");
        group.MapGet("/", ReadAsync)
            .RequireAuthorization(AgentstrationPolicies.CanReadResources)
            .Produces<ReferencePolicySnapshot>()
            .WithSummary("Read the Runtime processor catalog and effective decisions for the selected scope");
        group.MapGet("/execution-options", ReadExecutionOptionsAsync)
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources, AgentstrationPolicies.CanRunAgents)
            .Produces<ModelInputOverrideCatalog>()
            .WithSummary("List processors and rules eligible for an execution comparison");
        group.MapPut("/", WriteAsync)
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources)
            .Produces<ReferencePolicySnapshot>().ProducesProblem(400).ProducesProblem(412)
            .WithSummary("Replace local Runtime processor settings at the reviewed policy revision");
        group.MapPost("/simulate", SimulateAsync)
            .RequireAuthorization(AgentstrationPolicies.CanReadResources)
            .Produces<ReferenceSimulationResult>().ProducesProblem(400).Produces(StatusCodes.Status413PayloadTooLarge)
            .Accepts<ReferenceSimulationRequest>("application/json")
            .WithSummary("Test a reference rule or effective policy with synthetic handles and no execution");
    }

    private static ResourceScopeRef Selected(ICurrentRequestContext current) => current.AccessMode switch
    {
        ControlPlaneAccessMode.Instance => ResourceScopeRef.Instance,
        ControlPlaneAccessMode.Tenant or ControlPlaneAccessMode.TenantAdministration => ResourceScopeRef.Tenant(current.Current.TenantId),
        ControlPlaneAccessMode.Workspace => ResourceScopeRef.Workspace(current.Current.WorkspaceId),
        _ => throw new ReferencePolicyException("scope_unavailable")
    };

    private static async Task<IResult> ReadAsync(ICurrentRequestContext current, IRuntimeReferencePolicies policies,
        HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "no-store";
        try { return Results.Ok(await policies.ReadAsync(Selected(current), ct)); }
        catch (ReferencePolicyException ex) { return Problem(ex); }
    }

    private static async Task<IResult> ReadExecutionOptionsAsync(ICurrentRequestContext current,
        IRuntimeReferencePolicies policies, HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "no-store";
        if (current.Current.Restriction is not null) return Results.Forbid();
        try
        {
            var snapshot = await policies.ReadAsync(Selected(current), ct);
            ModelInputOverrideOption[] options =
            [
                .. snapshot.Processors.Where(processor => processor.Activation.Enabled).Select(processor =>
                    new ModelInputOverrideOption(processor.Id, null, false, ModelInputOverridePolicy.IsRequired(processor, snapshot))),
                .. snapshot.Rules.Where(rule => rule.Activation.Enabled).Select(rule =>
                    new ModelInputOverrideOption(rule.Rule.Id, rule.Rule.DisplayName, true, ModelInputOverridePolicy.IsRequired(rule)))
            ];
            return Results.Ok(new ModelInputOverrideCatalog(snapshot.Scope, options));
        }
        catch (ReferencePolicyException ex) { return Problem(ex); }
    }

    private static async Task<IResult> WriteAsync(ReferencePolicyChange change, ICurrentRequestContext current,
        IRuntimeReferencePolicies policies, IPlatformAuthorizationService platform, ISecurityAuditWriter audit,
        HttpResponse response, CancellationToken ct)
    {
        response.Headers.CacheControl = "no-store";
        try
        {
            var scope = Selected(current);
            if (change.Scope != scope || current.Current.Restriction != null) return Results.Forbid();
            if (change.Local == null || string.IsNullOrEmpty(change.Revision)) return Results.BadRequest();
            var existing = await policies.ReadAsync(scope, ct);
            if (change.Revision != existing.Revision) throw new ReferencePolicyException("revision_conflict");
            if (change.Local.BuiltinsDefaultEnabled != existing.Local.BuiltinsDefaultEnabled ||
                change.Local.BuiltinsEnabled != existing.Local.BuiltinsEnabled)
                throw new ReferencePolicyException("initial_only");
            if (change.Local.LimitOverrides is null) throw new ReferencePolicyException("invalid_limits");
            var limitsChanged = change.Local.LimitOverrides.Count != existing.Local.LimitOverrides.Count ||
                change.Local.LimitOverrides.Any(pair => !existing.Local.LimitOverrides.TryGetValue(pair.Key, out var value) || value != pair.Value);
            var issuanceChanged = change.Local.IssuanceEnabled != existing.Local.IssuanceEnabled;
            if ((issuanceChanged || limitsChanged) && (scope != ResourceScopeRef.Instance ||
                !await platform.IsPlatformAdministratorAsync(current.Current.PrincipalId, ct)))
                return Results.Forbid();
            var saved = await policies.WriteAsync(scope, change.Revision, change.Local, ct);
            await audit.WriteAsync(new("runtime.reference-policy.updated", ActorPrincipalId: current.ActorPrincipalId,
                TenantId: scope.Kind == ResourceScopeKind.Instance ? null : current.Current.TenantId,
                WorkspaceId: scope.Kind == ResourceScopeKind.Workspace ? scope.TargetId : null,
                ReasonCode: issuanceChanged ? (change.Local.IssuanceEnabled ? "resume" : "suspend")
                    : limitsChanged ? "limits" : "policy"), ct);
            return Results.Ok(saved);
        }
        catch (ReferencePolicyException ex) { return Problem(ex); }
    }

    private static async Task<IResult> SimulateAsync(HttpContext context, ICurrentRequestContext current,
        IRuntimeReferencePolicies policies, ReferenceSimulator simulator, CancellationToken ct)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        try
        {
            var snapshot = await policies.ReadAsync(Selected(current), ct);
            // JSON can encode one UTF-16 code unit in six bytes. Allow room for the rest of the request.
            var maximumBodyBytes = snapshot.Limits.MaximumInputLength * 6L + 64 * 1024;
            if (context.Request.ContentLength > maximumBodyBytes)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
                size.MaxRequestBodySize = maximumBodyBytes;

            var request = await context.Request.ReadFromJsonAsync<ReferenceSimulationRequest>(ct);
            if (request?.Input is null) return Results.BadRequest();
            if (request.Scope != snapshot.Scope) return Results.Forbid();
            return Results.Ok(simulator.Simulate(snapshot, request, ct));
        }
        catch (ReferencePolicyException ex) { return Problem(ex); }
        catch (JsonException) { return Results.BadRequest(); }
        catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
    }

    private static IResult Problem(ReferencePolicyException ex) =>
        Results.Problem(statusCode: ex.Code == "revision_conflict" ? 412 : 400,
            title: "Runtime reference policy could not be applied",
            extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
}
