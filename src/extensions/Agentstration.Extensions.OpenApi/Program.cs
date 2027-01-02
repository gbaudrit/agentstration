using System.Reflection;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Extensions.OpenApi;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
var extensionVersion = typeof(OpenApiOptions).Assembly
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
    ?? throw new InvalidOperationException("The OpenAPI extension version is missing.");
builder.Services.AddSingleton<IValidateOptions<OpenApiOptions>, OpenApiOptionsValidator>();
builder.Services.AddOptions<OpenApiOptions>()
    .Bind(builder.Configuration.GetSection(OpenApiOptions.SectionName))
    .ValidateOnStart();
builder.Services.AddSingleton<OpenApiOperationalConfiguration>();
builder.Services.AddSingleton<IAepOperationalConfiguration>(sp => sp.GetRequiredService<OpenApiOperationalConfiguration>());
builder.Services.AddSingleton<IOpenApiAddressResolver, SystemOpenApiAddressResolver>();
builder.Services.AddSingleton<OpenApiDestinationPolicy>();
builder.Services.AddSingleton<OpenApiContractParser>();
builder.Services.AddHttpClient("openapi-secret-access").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddTransient<IAepConnectedServiceOperationDiscovery, OpenApiConnectedServiceDiscovery>();
builder.Services.AddTransient<IAepConnectedServiceOperationAcquisition, OpenApiConnectedServiceAcquisition>();
builder.Services.AddHttpClient<OpenApiService>()
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        MaxConnectionsPerServer = 8,
        ConnectTimeout = TimeSpan.FromSeconds(10)
    });
builder.Services.AddAgentstrationAep(options =>
{
    options.OperationalConfigurationEnabled = true;
    options.Extension = new AepExtensionIdentity(
        "Agentstration.Extensions.OpenApi", "OpenAPI Discovery and Acquisition", extensionVersion,
        "Bounded governed OpenAPI 3.0 and 3.1 contract discovery and explicit operation invocation.");
    options.McpServers.Add(new("openapi", "/mcp"));
    options.SchemaFormats.Add(new AepSchemaFormatContribution(
        "openapi.validation", "openapi", "OpenAPI", "1.0.0",
        ["https://spec.openapis.org/oas/3.0", "https://spec.openapis.org/oas/3.1"],
        new(new("openapi", "openapi_validate_definition"), new("openapi", "openapi_validate_instance")),
        Description: "Validates OpenAPI 3.0 and 3.1 JSON or YAML contracts under bounded reference rules."));
    options.Tools.Add(new("openapi.contract.discover", "Discover OpenAPI contracts", new("openapi", "openapi_discover"),
        "Discover only explicit bounded same-origin OpenAPI candidates; discovery does not grant execution authority."));
    options.Tools.Add(new("openapi.operation.invoke", "Invoke selected OpenAPI operation", new("openapi", "openapi_invoke"),
        "Invoke exactly one promoted selector tied to an exact discovered contract digest."));
    options.Capabilities[AepDeclarativeCatalogueProtocol.DataSourceProfilesCapability] = new(AepDeclarativeCatalogueProtocol.Version);
    OpenApiConnectedService.Contribute(options);
    options.Capabilities[AepDeclarativeCatalogueProtocol.ConnectedServiceTypesCapability] = new(AepDeclarativeCatalogueProtocol.Version);
});
builder.Services.AddDeclarativeCatalogue(OpenApiConnectedService.PublishFlows());
builder.Services.AddDeclarativeCatalogue(OpenApiConnectedService.PublishTypes());
builder.Services.AddDeclarativeCatalogue(OpenApiGovernedCatalogue.Create());
builder.Services.AddDeclarativeCatalogue(OpenApiGovernedCatalogue.CreateToolSet());
builder.Services.AddDeclarativeCatalogue(OpenApiGovernedCatalogue.CreateScoped());
builder.Services.AddAepEnrollmentAuthentication(builder.Configuration);
builder.Services.AddMcpServer().WithHttpTransport().WithToolsFromAssembly();

var app = builder.Build();
app.MapAgentstrationAep();
app.MapMcp("/mcp");
await app.RunAsync();

public partial class Program;
