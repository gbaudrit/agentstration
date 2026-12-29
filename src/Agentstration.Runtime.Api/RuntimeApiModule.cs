using Agentstration.Runtime.Api.Api;
using Agentstration.Runtime.Contracts;
using Agentstration.Runtime.Core;
using Microsoft.Extensions.Options;
using Agentstration.Web;
using Agentstration.Web.Api.Management;
using Agentstration.Web.Api.Models;

namespace Agentstration.Runtime.Api;

public static class RuntimeApiModule
{
    public static IServiceCollection AddRuntimeApi(this IServiceCollection services)
    {
        services.AddOptions<RuntimeReferenceTransportOptions>()
            .BindConfiguration(RuntimeReferenceTransportOptions.SectionName)
            .Validate(options => options.IsValid(), "Runtime Reference transport requires a valid internal origin, port and timeout.")
            .ValidateOnStart();
        services.AddHttpClient<RuntimeReferenceHttpClient>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton<RuntimeReferenceResolutionProof>();
        services.AddTransient<IRuntimeReferenceReadTransport, RuntimeReferenceResolutionTransport>();
        return services;
    }

    public static IApplicationBuilder UseRuntimeReferenceInternalListener(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(RuntimeReferenceTransport.BasePath)
                && !RuntimeReferenceEndpoints.IsInternalListener(context,
                    context.RequestServices.GetRequiredService<IOptionsMonitor<RuntimeReferenceTransportOptions>>().CurrentValue))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(context);
        });

    public static IEndpointRouteBuilder MapRuntimeApi(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapAgentstrationRuntimeApi();
        Agentstration.Web.Api.Runtime.RuntimeToolInputsEndpoint.MapFlow(endpoints);
        endpoints.MapAwpRuntimeWorkerEndpoints();
        endpoints.MapRuntimeReferenceEndpoints();
        RuntimeObservabilityEndpoints.Map(endpoints);
        RuntimeReferencePolicyEndpoints.Map(endpoints);
        RuntimeProfileEndpoints.Map(endpoints.MapGroup("/api/runtimeprofiles"));
        RouteAndExecuteEndpoint.Map(endpoints.MapGroup("/api"));
        return endpoints;
    }
}
