using Agentstration.Identity.Contracts;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Pages;
using Agentstration.Web.Components.State;
using Agentstration.Web.Console;
using Agentstration.Web.Features.Flows.Designer;
using Agentstration.Web.FlowDesigner.Backend;
using Agentstration.Web.FlowDesigner.DependencyInjection;
using Agentstration.Web.Security;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Agentstration.Web.Configuration;

public static class WebConsoleServiceCollectionExtensions
{
    public static IServiceCollection AddAgentstrationWebConsole(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        services.AddOptions<AgentstrationWebOptions>()
            .Bind(configuration.GetSection(AgentstrationWebOptions.SectionName))
            .Validate(Validate, "API base addresses must be absolute HTTP(S) URIs and timeouts must be between 1 and 120 seconds.")
            .ValidateOnStart();
        var configured = configuration.GetSection(AgentstrationWebOptions.SectionName).Get<AgentstrationWebOptions>() ?? new();
        services.AddHttpContextAccessor();
        services.TryAddSingleton(TimeProvider.System);
        services.AddAgentstrationConsoleComponents();
        services.AddScoped<BootstrapAepSelectionHandoff>();
        services.AddAgentstrationConsoleApiClients(configured);
        services.AddAgentstrationConsoleRealtime(configured);
        // Authentication and authorization belong to the authoritative Identity API composition.
        return services;
    }

    internal static IServiceCollection AddAgentstrationConsoleComponents(this IServiceCollection services)
    {
        services.AddAgentstrationWebComponents();
        services.Replace(ServiceDescriptor.Scoped<IConsoleContextProvider, ConsoleContextProvider>());
        services.Replace(ServiceDescriptor.Scoped<IConsoleContextSwitchResolver, ConsoleContextSwitchResolver>());
        services.Replace(ServiceDescriptor.Scoped<IResourceSearchProvider, ConsoleResourceSearchProvider>());
        services.Replace(ServiceDescriptor.Scoped<ICommandPaletteFallbackProvider, ConsoleEntryCommandFallbackProvider>());
        services.AddAgentstrationFlowDesigner();
        services.AddScoped<PackInformationTargets>();
        services.AddScoped<PlatformDashboardService>();
        services.Replace(ServiceDescriptor.Scoped<IPlatformStatusProvider>(provider => provider.GetRequiredService<PlatformDashboardService>()));
        services.AddScoped<IFlowDesignerBackend, FlowDesignerBackend>();
        services.AddScoped<IFlowDesignerResourceProvider, FlowDesignerResourceProvider>();

        return services;
    }

    internal static IServiceCollection AddAgentstrationConsoleApiClients(
        this IServiceCollection services,
        AgentstrationWebOptions configured)
    {
        AddClient<RuntimeApiClient, IRuntimeApiClient>(services, configured.RuntimeApi);
        AddClient<ExecutionComparisonApiClient, IExecutionComparisonApiClient>(services, configured.RuntimeApi);
        AddClient(services, CleanupApiClient.RuntimeClient, configured.RuntimeApi);
        AddClient(services, CleanupApiClient.FlowClient, configured.FlowApi);
        AddClient(services, CleanupApiClient.ManagementClient, configured.ManagementApi);
        AddClient(services, CleanupApiClient.WorkClient, configured.WorkApi);
        services.AddScoped<ICleanupApiClient, CleanupApiClient>();
        AddClient<WorkApiClient, IWorkApiClient>(services, configured.WorkApi);
        AddClient<ConsoleNotificationSource, IConsoleNotificationSource>(services, configured.WorkApi);
        AddClient<EntryAdministrationApiClient, IEntryAdministrationApiClient>(services, configured.WorkApi);
        AddClient<ConsoleEntryInteractionApiClient, IConsoleEntryInteractionApiClient>(services, configured.WorkApi);
        AddClient<FlowApiClient, IFlowApiClient>(services, configured.FlowApi);
        AddClient<ToolGovernanceAuditApiClient, IToolGovernanceAuditClient>(services, configured.RuntimeApi);
        AddClient<ManagementApiClient, IManagementApiClient>(services, configured.ManagementApi);
        AddClient<IdentityAdministrationApiClient, IIdentityAdministrationApiClient>(services, configured.ManagementApi);
        AddClient<HttpUserPreferencesClient, IUserPreferencesClient>(services, configured.ManagementApi);
        AddClient<ModelProvidersApiClient, IModelProvidersClient>(services, configured.ManagementApi);
        AddClient<ModelsApiClient, IModelsClient>(services, configured.ManagementApi);
        AddClient<ExtensionsApiClient, IExtensionsClient>(services, configured.ManagementApi);
        AddClient<SourceConsoleApiClient, ISourceConsoleApiClient>(services, configured.ManagementApi);
        AddClient<SourceProvidersApiClient, ISourceProvidersClient>(services, configured.ManagementApi);
        AddClient<SourceRegistriesApiClient, ISourceRegistriesClient>(services, configured.ManagementApi);
        AddClient<ModelProfilesApiClient, IModelProfilesClient>(services, configured.ManagementApi);
        AddClient<AgentsModelApiClient, IAgentsModelClient>(services, configured.ManagementApi);
        AddClient<RuntimeProfilesApiClient, IRuntimeProfilesClient>(services, configured.ManagementApi);
        AddClient<PacksApiClient, IPacksClient>(services, configured.ManagementApi);
        AddSensitiveClient<BootstrapProfilesApiClient, IBootstrapProfilesApiClient>(services, configured.ManagementApi);
        AddSensitiveClient<BootstrapStartupApiClient, IBootstrapStartupApiClient>(services, configured.ManagementApi);
        AddClient<TriggerApiClient, ITriggerApiClient>(services, configured.ManagementApi);
        AddClient<ResourcePlansApiClient, IResourcePlansApiClient>(services, configured.ManagementApi);
        AddClient<ToolsApiClient, IToolsClient>(services, configured.ManagementApi);
        AddClient<ToolSetsApiClient, IToolSetsClient>(services, configured.ManagementApi);
        AddClient<SystemExplorerApiClient, ISystemExplorerClient>(services, configured.ManagementApi);
        services.Replace(ServiceDescriptor.Scoped<ISystemGraphStreamClient>(provider => (ISystemGraphStreamClient)provider.GetRequiredService<ISystemExplorerClient>()));
        AddClient<SystemOperationsClient, ISystemOperationsClient>(services, configured.ManagementApi);
        AddClient<ReconciliationApiClient, IReconciliationClient>(services, configured.ManagementApi);
        AddClient<KnowledgeSourcesApiClient, IKnowledgeSourcesClient>(services, configured.ManagementApi);
        AddClient<KnowledgeDefinitionsApiClient, KnowledgeDefinitionsApiClient>(services, configured.ManagementApi);
        AddClient<DataSourcesApiClient, IDataSourcesClient>(services, configured.ManagementApi);
        AddClient<DataSourceProfilesApiClient, IDataSourceProfilesClient>(services, configured.ManagementApi);
        AddClient<ArtifactsApiClient, IArtifactsClient>(services, configured.ManagementApi);
        AddClient<ToolCategoriesApiClient, IToolCategoriesClient>(services, configured.ManagementApi);
        AddClient<ToolDefinitionsApiClient, IToolDefinitionsClient>(services, configured.ManagementApi);
        AddSensitiveClient<SecretsApiClient, ISecretsClient>(services, configured.ManagementApi);
        AddClient<ParametersApiClient, IParametersClient>(services, configured.ManagementApi);
        AddClient<ConnectedServicesApiClient, IConnectedServicesClient>(services, configured.ManagementApi);
        AddClient<ConnectedServiceOperationsApiClient, IConnectedServiceOperationsClient>(services, configured.ManagementApi);
        services.AddScoped<SourceSampleSelectionState>();
        services.AddScoped<ExecutionComparisonSelection>();
        AddClient<SourceAuthoringApiClient, ISourceAuthoringClient>(services, configured.ManagementApi);
        AddClient<StoragesApiClient, IStoragesClient>(services, configured.ManagementApi);
        AddClient<TransformationFunctionsApiClient, ITransformationFunctionsClient>(services, configured.ManagementApi);
        AddClient<StoragesApiClient, IStorageTypesClient>(services, configured.ManagementApi);
        AddClient<SchemasApiClient, ISchemasClient>(services, configured.ManagementApi);
        AddClient<StructuredModelsApiClient, IStructuredModelsClient>(services, configured.ManagementApi);
        AddSensitiveClient<StoresApiClient, IStoresClient>(services, configured.ManagementApi);
        AddClient<DataMaterializationsApiClient, IDataMaterializationsClient>(services, configured.ManagementApi);
        AddClient<ResourceScopeInventoryApiClient, IResourceScopeInventoryClient>(services, configured.ManagementApi);
        AddClient<ResourceAccessPolicyApiClient, IResourceAccessPolicyClient>(services, configured.ManagementApi);
        AddClient<ResourceLifecycleApiClient, IResourceLifecycleClient>(services, configured.ManagementApi);
        AddClient<ManagementApiClient, IAgentRunnerManagementClient>(services, configured.ManagementApi);
        AddClient<RuntimeApiClient, IAgentRunnerRuntimeClient>(services, configured.RuntimeApi);
        services.AddScoped<IConsoleContextHttpClientFactory, ConsoleContextHttpClientFactory>();
        return services;
    }

    internal static IServiceCollection AddAgentstrationConsoleRealtime(
        this IServiceCollection services,
        AgentstrationWebOptions configured)
    {
        services.AddSingleton<ConsoleRealtimeSession>();
        services.AddSingleton<IConsoleRealtimeConnectionConfigurator>(provider => provider.GetRequiredService<ConsoleRealtimeSession>());
        services.AddScoped<IAgentstrationEventStream, HttpAgentstrationEventStream>();
        services.AddScoped<IWorkOperationsRealtimeClient>(provider => new WorkOperationsRealtimeClient(
            new Uri(new Uri(configured.WorkApi.BaseAddress, UriKind.Absolute), "hubs/workplace"),
            provider.GetRequiredService<ConsoleRealtimeSession>(),
            provider.GetRequiredService<ILogger<WorkOperationsRealtimeClient>>()));
        return services;
    }

    private static void AddClient<TImplementation, TContract>(IServiceCollection services, ApiEndpointOptions options)
        where TImplementation : class, TContract
        where TContract : class
    {
        var name = typeof(TContract).Name;
        Configure(services.AddHttpClient(name), options);
        services.Replace(ServiceDescriptor.Scoped<TContract>(provider => ActivatorUtilities.CreateInstance<TImplementation>(
            provider,
            provider.GetRequiredService<IConsoleContextHttpClientFactory>().CreateClient(name))));
    }

    private static void AddClient(IServiceCollection services, string name, ApiEndpointOptions options) =>
        Configure(services.AddHttpClient(name), options);

    private static void AddSensitiveClient<TImplementation, TContract>(IServiceCollection services, ApiEndpointOptions options)
        where TImplementation : class, TContract
        where TContract : class
    {
        var name = typeof(TContract).Name;
        ConfigureClient(services.AddHttpClient(name), options);
        services.Replace(ServiceDescriptor.Scoped<TContract>(provider => ActivatorUtilities.CreateInstance<TImplementation>(
            provider,
            provider.GetRequiredService<IConsoleContextHttpClientFactory>().CreateClient(name))));
    }

    private static void Configure(IHttpClientBuilder builder, ApiEndpointOptions options)
    {
        ConfigureClient(builder, options).AddStandardResilienceHandler(resilience =>
        {
            resilience.AttemptTimeout.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
            resilience.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(Math.Min(120, options.TimeoutSeconds * 3));
            resilience.Retry.MaxRetryAttempts = 2;
        });
    }

    private static IHttpClientBuilder ConfigureClient(IHttpClientBuilder builder, ApiEndpointOptions options)
    {
        var baseAddress = new Uri(options.BaseAddress, UriKind.Absolute);
        builder.ConfigureHttpClient(client =>
        {
            client.BaseAddress = baseAddress;
            client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
            client.DefaultRequestHeaders.Add("X-Agentstration-Client", "Agentstration.Web");
        });
        if (options.ForwardSessionCookie)
        {
            builder.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });
            builder.AddHttpMessageHandler(provider => new ConsoleApiSessionHandler(
                provider.GetRequiredService<IHttpContextAccessor>(),
                provider.GetRequiredService<ICurrentRequestContext>(),
                baseAddress,
                AgentstrationAuthenticationDefaults.ApplicationCookie));
        }
        return builder;
    }

    private static bool Validate(AgentstrationWebOptions options) => ValidateEndpoint(options.WorkApi) &&
        ValidateEndpoint(options.ManagementApi) && ValidateEndpoint(options.RuntimeApi) && ValidateEndpoint(options.FlowApi) &&
        (string.IsNullOrWhiteSpace(options.WorkplaceBaseUrl) || Uri.TryCreate(options.WorkplaceBaseUrl, UriKind.Absolute, out var workplace) && workplace.Scheme is "http" or "https");

    private static bool ValidateEndpoint(ApiEndpointOptions options) =>
        options.TimeoutSeconds is >= 1 and <= 120 &&
        Uri.TryCreate(options.BaseAddress, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
