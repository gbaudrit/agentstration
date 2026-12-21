using Agentstration.Web.Api.Runtime;

namespace Agentstration.Web;

public static class RuntimeEndpoints
{
    public static IEndpointRouteBuilder MapAgentstrationRuntimeApi(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/runtime/runs")
            .RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.Authenticated)
            .AddEndpointFilter(async (context, next) => await RuntimeHttp.ExecuteAsync(async () =>
            {
                RuntimeHttp.RequireApiVersion(context.HttpContext.Request);
                return (IResult)(await next(context))!;
            }));
        CreateRuntimeRunEndpoint.Map(group);
        ListRuntimeRunsEndpoint.Map(group);
        GetRuntimeRunEndpoint.Map(group);
        DeleteRuntimeRunEndpoint.Map(group);
        ListRuntimeRunEventsEndpoint.Map(group);
        StreamRuntimeRunEventsEndpoint.Map(group);
        CancelRuntimeRunEndpoint.Map(group);
        RuntimeToolInputsEndpoint.Map(group);
        RetryRuntimeRunEndpoint.Map(group);
        var agents = endpoints.MapGroup("/api/runtime/agents")
            .RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.Authenticated);
        GetAgentRuntimeReadinessEndpoint.Map(agents);
        PrepareAgentRuntimeEndpoint.Map(agents);
        var namespacedAgents = endpoints.MapGroup("/api/runtime/namespaces/{namespace}/agents")
            .RequireAuthorization(Agentstration.Web.Security.AgentstrationPolicies.Authenticated);
        GetAgentRuntimeReadinessEndpoint.MapNamespaced(namespacedAgents);
        PrepareAgentRuntimeEndpoint.MapNamespaced(namespacedAgents);
        return endpoints;
    }
}
