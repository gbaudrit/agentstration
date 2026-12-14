using System.Globalization;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Agentstration.Web.Api.Runtime;
using Agentstration.Web.Security;

namespace Agentstration.Runtime.Api.Api;

internal static class RuntimeObservabilityEndpoints
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var metrics = endpoints.MapGroup("/api/runtime/metrics").RequireAuthorization(AgentstrationPolicies.ScopedOperation);
        metrics.MapGet("/", ReadMetricsAsync).Produces<RuntimeAssignmentMetrics>()
            .WithSummary("Read bounded Runtime assignment metrics for the selected scope");
        metrics.MapGet("/export", ExportMetricsAsync).Produces<string>(StatusCodes.Status200OK, "text/csv")
            .WithSummary("Export authorized Runtime assignment metrics as CSV");

        var workers = endpoints.MapGroup("/api/runtime/workers")
            .RequireAuthorization(AgentstrationPolicies.PlatformAdmin);
        workers.MapGet("/", async (IRuntimeObservabilityQueryService service, CancellationToken token) =>
                Results.Ok(await service.ListWorkersAsync(token)))
            .Produces<RuntimeWorkerSummaryResponse[]>()
            .WithSummary("List enrolled Runtime Workers and their live presence");
        workers.MapGet("/{workerId:guid}/summary", async (Guid workerId, IRuntimeObservabilityQueryService service, CancellationToken token) =>
        {
            var worker = await service.GetWorkerSummaryAsync(workerId, token);
            return worker is null ? Results.NotFound() : Results.Ok(worker);
        }).Produces<RuntimeWorkerSummaryResponse>().Produces(StatusCodes.Status404NotFound).WithSummary("Inspect one enrolled Runtime Worker without loading assignment history");
        workers.MapGet("/{workerId:guid}", async (Guid workerId, IRuntimeObservabilityQueryService service,
                CancellationToken token) =>
            {
                var worker = await service.GetWorkerAsync(workerId, token);
                return worker is null ? Results.NotFound() : Results.Ok(worker);
            })
            .Produces<RuntimeWorkerDetailsResponse>()
            .Produces(StatusCodes.Status404NotFound)
            .WithSummary("Get Runtime Worker presence and assignment history");

        var runtime = endpoints.MapGroup("/api/runtime")
            .RequireAuthorization(AgentstrationPolicies.CanReadRuns);
        runtime.MapGet("/agent-instances", async (string? scopeRef, IRuntimeObservabilityQueryService service,
                RuntimeRunService runs, ICurrentRequestContext requestContext, CancellationToken token) =>
            {
                var scope = RuntimeHttp.CurrentScope(requestContext,
                    string.IsNullOrWhiteSpace(scopeRef) ? null : ResourceScopeRef.Parse(scopeRef));
                await runs.AuthorizeReadAsync(scope, token);
                return Results.Ok(await service.ListAgentInstancesExactAsync(scope.ScopeRef, token));
            })
            .Produces<AgentInstanceResponse[]>()
            .WithSummary("List active Agent instances observed in the current Workspace");
        runtime.MapGet("/placements/{targetKind}/{runId}", async (string targetKind, string runId, string? scopeRef,
                IRuntimeObservabilityQueryService service, RuntimeRunService runs, ICurrentRequestContext requestContext,
                CancellationToken token) =>
            {
                if (!Enum.TryParse<RuntimeAssignmentTargetKind>(targetKind, true, out var kind))
                    return Results.BadRequest();
                var scope = RuntimeHttp.CurrentScope(requestContext,
                    string.IsNullOrWhiteSpace(scopeRef) ? null : ResourceScopeRef.Parse(scopeRef));
                await runs.AuthorizeReadAsync(scope, token);
                var placement = await service.GetPlacementExactAsync(scope.ScopeRef, kind, runId, token);
                return placement is null ? Results.NotFound() : Results.Ok(placement);
            })
            .Produces<RuntimeAssignmentPlacementResponse>()
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .WithSummary("Get durable Worker placement and attempt history for a Runtime or Flow Run");
    }

    private static Task<IResult> ReadMetricsAsync(string? scopeRef, IRuntimeObservabilityQueryService service,
        ICurrentRequestContext requestContext, CancellationToken token) => MetricsAsync(scopeRef, false, service, requestContext, token);

    private static Task<IResult> ExportMetricsAsync(string? scopeRef, IRuntimeObservabilityQueryService service,
        ICurrentRequestContext requestContext, CancellationToken token) => MetricsAsync(scopeRef, true, service, requestContext, token);

    private static Task<IResult> MetricsAsync(string? scopeRef, bool export, IRuntimeObservabilityQueryService service,
        ICurrentRequestContext requestContext, CancellationToken token) => RuntimeHttp.ExecuteAsync(async () =>
    {
        ResourceScopeRef? requested = null;
        if (scopeRef is not null)
        {
            if (!ResourceScopeRef.TryParse(scopeRef, out var parsed))
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "invalid_resource_scope");
            requested = parsed;
        }
        var scope = RuntimeHttp.CurrentScope(requestContext, requested);
        var metrics = await service.GetAssignmentMetricsAsync(scope.AccessScopeRef, scope.ScopeRef, export, token);
        if (!export) return Results.Ok(metrics);
        var lines = metrics.Assignments.Select(metric => string.Create(CultureInfo.InvariantCulture,
            $"{metrics.ScopeRef.Value},{metric.State},{metric.Count},{(metrics.Partial ? "true" : "false")}"));
        return Results.Text($"scope,state,count,partial\r\n{string.Join("\r\n", lines)}\r\n", "text/csv");
    });
}
