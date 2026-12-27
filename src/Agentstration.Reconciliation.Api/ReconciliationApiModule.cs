using Agentstration.Reconciliation.Contracts;
using Agentstration.SystemGraph;
using Agentstration.Web.Security;

namespace Agentstration.Reconciliation.Api;

public static class ReconciliationApiModule
{
    public static IEndpointRouteBuilder MapReconciliationApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/system-reconciliation").RequireAuthorization(AgentstrationPolicies.CanReadResources);
        group.AddEndpointFilter(async (context, next) => { context.HttpContext.Response.Headers.CacheControl = "no-store"; return await next(context); });
        group.MapPost("/preview", async (ReconciliationPreviewRequest body, IReconciliationPreviewService service, CancellationToken ct) =>
            await RespondAsync(() => service.PreviewAsync(body, ct)))
            .Produces<ReconciliationPreview>().WithSummary("Preview selected dependency reconciliation without mutations");
        group.MapPost("/revalidate", async (ReconciliationRevalidationRequest body, IReconciliationPreviewService service, CancellationToken ct) =>
            await RespondAsync(() => service.RevalidateAsync(body, ct)))
            .Produces<ReconciliationPreview>().WithSummary("Revalidate the relevant evidence of a reconciliation review");
        group.MapPost("/execute", async (ReconciliationExecutionRequest body, IReconciliationExecutionService service, CancellationToken ct) =>
            await RespondAsync(() => service.ExecuteAsync(body, ct)))
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources)
            .Produces<ReconciliationExecutionResult>().WithSummary("Confirm execution of a reviewed reconciliation plan");
        group.MapGet("/operations/{id:guid}", async (Guid id, IReconciliationExecutionService service, CancellationToken ct) =>
            await RespondAsync(() => service.GetAsync(id, ct)))
            .Produces<ReconciliationExecutionResult>().Produces(404).WithSummary("Read authorized reconciliation outcomes");
        group.MapPost("/operations/{id:guid}/resume", async (Guid id, IReconciliationExecutionService service, CancellationToken ct) =>
            await RespondAsync(() => service.ResumeAsync(id, ct)))
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources)
            .Produces<ReconciliationExecutionResult>().Produces(404).WithSummary("Resume an accepted reconciliation operation");
        group.MapPost("/operations/{id:guid}/cancel", async (Guid id, IReconciliationExecutionService service, CancellationToken ct) =>
            await RespondAsync(() => service.CancelAsync(id, ct)))
            .RequireAuthorization(AgentstrationPolicies.CanWriteResources)
            .Produces<ReconciliationExecutionResult>().Produces(404).WithSummary("Cancel remaining reconciliation actions");
        return endpoints;
    }
    private static async Task<IResult> RespondAsync<T>(Func<Task<T>> action)
    {
        try
        {
            var result = await action();
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (ReconciliationPreviewException error)
        {
            var statusCode = error.Code switch
            {
                "reconciliation_request_invalid" => 400,
                "reconciliation_execution_forbidden" => 403,
                "reconciliation_operation_unavailable" => 404,
                _ => 409
            };
            return Results.Problem(statusCode: statusCode, title: error.Code);
        }
        catch (SystemGraphException error) { return Results.Problem(statusCode: error.Code == "system_graph_forbidden" ? 403 : error.Code == "system_graph_changed" ? 409 : 503, title: "reconciliation_context_unavailable"); }
        catch (ArgumentException) { return Results.Problem(statusCode: 400, title: "reconciliation_request_invalid"); }
    }
}
