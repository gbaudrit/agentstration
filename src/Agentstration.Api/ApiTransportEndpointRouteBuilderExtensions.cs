using Agentstration.Agents.Api;
using Agentstration.Artifacts.Api;
using Agentstration.Bootstrap.Api;
using Agentstration.ConnectedServices.Api;
using Agentstration.DataSources.Api;
using Agentstration.Extensions.Api;
using Agentstration.Flows.Api;
using Agentstration.Functions.Api;
using Agentstration.Identity.Api;
using Agentstration.Infrastructure;
using Agentstration.Knowledge.Api;
using Agentstration.Models.Api;
using Agentstration.Packs.Api;
using Agentstration.Parameters.Api;
using Agentstration.Reconciliation.Api;
using Agentstration.ResourcePlanning.Api;
using Agentstration.Resources.Api;
using Agentstration.Runtime.Api;
using Agentstration.Schemas.Api;
using Agentstration.Secrets.Api;
using Agentstration.Sources.Api;
using Agentstration.Storage.Api;
using Agentstration.Stores.Api;
using Agentstration.SystemGraph.Api;
using Agentstration.SystemOperations.Api;
using Agentstration.Systems.Api;
using Agentstration.Tools.Api;
using Agentstration.Triggers.Api;
using Agentstration.Web.Configuration;
using Agentstration.Work.Api;
using Agentstration.Workplace.Api;

namespace Agentstration.Web;

public static class ApiTransportEndpointRouteBuilderExtensions
{
    public static WebApplication MapAgentstrationApi(this WebApplication app)
    {
        if (app.Environment.IsDevelopment() || app.Environment.IsEnvironment("Testing"))
            app.MapAgentstrationOpenApi();

        app.MapGet("/health", () => Results.Ok(new { status = "healthy" })).AllowAnonymous();
        app.MapGet("/health/live", () => Results.Ok(new { status = "healthy" })).AllowAnonymous();
        app.MapGet("/health/ready", (IInstanceInitializationCoordinator initialization, BootstrapStartupState startup) => initialization.IsReady && startup.IsReady
            ? Results.Ok(new { status = "ready" })
            : Results.StatusCode(StatusCodes.Status503ServiceUnavailable)).AllowAnonymous();
        app.MapIdentityApi();
        app.MapArtifactsApi();
        app.MapKnowledgeApi();
        app.MapDataSourcesApi();
        app.MapBootstrapApi();
        app.MapConnectedServicesApi();
        app.MapStorageApi();
        app.MapStoresApi();
        app.MapFunctionsApi();
        app.MapAgentsApi();
        app.MapTriggersApi();
        app.MapSourcesApi();
        app.MapModelsApi();
        app.MapPacksApi();
        app.MapParametersApi();
        app.MapSchemasApi();
        app.MapSecretsApi();
        app.MapToolsApi();
        app.MapResourcesApi();
        app.MapSystemGraphApi();
        app.MapSystemOperationsApi();
        app.MapSystemsApi();
        app.MapReconciliationApi();
        app.MapResourcePlanningApi();
        app.MapExtensionsApi();
        app.MapWorkApi();
        app.MapWorkplaceApi();
        app.MapFlowsApi();
        app.MapRuntimeApi();
        app.MapExecutionComparisonApi();
        if (app.Environment.IsDevelopment()) app.MapModelDiagnostics();
        return app;
    }
}
