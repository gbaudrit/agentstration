using Agentstration.Agents;
using Agentstration.Application.Work;
using Agentstration.Coding;
using Agentstration.Extensions.Aep;
using Agentstration.Flows.Application;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.Infrastructure.Agents;
using Agentstration.ModelProviders;
using Agentstration.Models;
using Agentstration.ResourceManagement;
using Agentstration.ResourcePlanning;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Core;
using Agentstration.Security.AspNetCoreIdentity;
using Agentstration.Sources;
using Agentstration.Web.Components;
using Agentstration.Web.Components.Localization;
using Agentstration.Web.Configuration;
using Agentstration.Web.Security;
using Agentstration.Work;

namespace Agentstration.Web.Hosting;

internal sealed record StandaloneHostComposition(
    ApiAuthenticationOptions Authentication,
    GenAiObservabilityOptions GenAiObservability,
    string? TestingDataDirectory,
    bool ApiOnlyTesting);

internal static class StandaloneHostCompositionExtensions
{
    internal static WebApplicationBuilder AddAgentstrationAdditionalSettings(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(builder.Configuration.LoadAgentstrationAdditionalSettings(builder.Environment.ContentRootPath));
        return builder;
    }

    internal static StandaloneHostComposition AddAgentstrationStandaloneHost(this WebApplicationBuilder builder)
    {
        var bootstrapOptions = new LocalBootstrapOptions();
        var configuredAuthentication = builder.Configuration.GetSection("Agentstration:Authentication").Get<ApiAuthenticationOptions>() ?? new();
        if (string.Equals(configuredAuthentication.Mode, ApiAuthenticationOptions.Development, StringComparison.OrdinalIgnoreCase))
        {
            bootstrapOptions.ExternalIdentityIssuer = configuredAuthentication.DevelopmentIssuer;
            bootstrapOptions.ExternalIdentitySubject = configuredAuthentication.DevelopmentSubject;
            bootstrapOptions.PrincipalDisplayName = configuredAuthentication.DevelopmentDisplayName;
            bootstrapOptions.GrantPlatformAdministrator = configuredAuthentication.DevelopmentGrantPlatformAdministrator;
        }

        var genAiObservability = builder.Configuration.GetSection(GenAiObservabilityOptions.SectionName).Get<GenAiObservabilityOptions>() ?? new();
        genAiObservability.Validate(builder.Environment.IsDevelopment());
        var toolExecutionCapture = builder.Configuration.GetSection("Agentstration:ToolExecution").Get<ToolExecutionCaptureOptions>() ?? new();
        toolExecutionCapture.Validate();

        var isTesting = builder.Environment.IsEnvironment("Testing");
        var apiOnlyTesting = isTesting
            && builder.Configuration.GetValue("Agentstration:Testing:ApiOnly", false);
        var hostedServicesEnabled = !isTesting
            || builder.Configuration.GetValue("Agentstration:Testing:HostedServicesEnabled", false);
        var openTelemetryEnabled = !isTesting
            || builder.Configuration.GetValue("Agentstration:Testing:OpenTelemetryEnabled", false);
        var configuredDataDirectory = builder.Configuration["Data:Directory"];
        var ownsTestingDataDirectory = isTesting
            && (string.IsNullOrWhiteSpace(configuredDataDirectory)
                || string.Equals(configuredDataDirectory, ".agentstration", StringComparison.Ordinal));
        var testingStorageDirectory = isTesting
            ? Path.Combine(Path.GetTempPath(), "agentstration-web-tests", Guid.NewGuid().ToString("N"))
            : null;
        var dataDirectory = ownsTestingDataDirectory
            ? testingStorageDirectory!
            : configuredDataDirectory ?? Path.Combine(builder.Environment.ContentRootPath, ".agentstration");
        if (ownsTestingDataDirectory) builder.Configuration["Data:Directory"] = dataDirectory;
        Directory.CreateDirectory(dataDirectory);

        var storageOptions = (builder.Configuration.GetSection(AgentstrationStorageOptions.SectionName).Get<AgentstrationStorageOptions>() ?? new()) with
        {
            ConnectionString = builder.Configuration.GetConnectionString("Agentstration")
        };
        var storageProvider = storageOptions.GetProvider();
        var identityConnectionString = storageProvider == AgentstrationStorageProvider.PostgreSql
            ? storageOptions.ConnectionString!
            : builder.Configuration.GetConnectionString("Identity")
                ?? $"Data Source={Path.Combine(testingStorageDirectory ?? dataDirectory, "identity.db")}";
        var dataProtectionKeysPath = configuredAuthentication.DataProtectionKeysPath;
        if (string.IsNullOrWhiteSpace(dataProtectionKeysPath))
        {
            dataProtectionKeysPath = Path.Combine(testingStorageDirectory ?? dataDirectory, "data-protection-keys");
        }

        var aiProvider = builder.Configuration["AI:Provider"] ?? "Managed";
        var useManagedProfileResolver = string.Equals(aiProvider, "Managed", StringComparison.OrdinalIgnoreCase);
        const string defaultAiEndpoint = "http://localhost:11434/v1/";
        var aiEndpoint = builder.Configuration["AI:Endpoint"] ?? defaultAiEndpoint;
        if (!Uri.TryCreate(aiEndpoint.EndsWith('/') ? aiEndpoint : aiEndpoint + '/', UriKind.Absolute, out var parsedAiEndpoint))
            throw new InvalidOperationException("AI:Endpoint must be an absolute URL.");
        var aiOptions = new AiProviderOptions(aiProvider, parsedAiEndpoint, builder.Configuration["AI:Model"] ?? "phi4-mini", builder.Configuration["AI:ApiKey"]);

        string? BuildSqliteConnectionString(string setting, string fileName)
        {
            if (storageProvider == AgentstrationStorageProvider.PostgreSql) return null;
            var path = builder.Configuration[setting] ?? Path.Combine(testingStorageDirectory ?? dataDirectory, fileName);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            return $"Data Source={path}";
        }

        var controlPlaneConnectionString = BuildSqliteConnectionString("Data:ControlPlanePath", "control-plane.db");
        var workPlaneConnectionString = BuildSqliteConnectionString("Data:WorkPlanePath", "work-plane.db");
        var flowConnectionString = BuildSqliteConnectionString("Data:FlowPath", "flow-plane.db");
        var runtimeConnectionString = BuildSqliteConnectionString("Data:RuntimePath", "runtime-plane.db");
        var sourceVerificationIndexOptions = builder.Configuration
            .GetSection(Agentstration.Infrastructure.Sources.SourceVerificationIndexOptions.SectionName)
            .Get<Agentstration.Infrastructure.Sources.SourceVerificationIndexOptions>() ?? new();
        var sourceRegistryTransportOptions = builder.Configuration
            .GetSection(Agentstration.Infrastructure.Sources.SourceRegistryTransportOptions.SectionName)
            .Get<Agentstration.Infrastructure.Sources.SourceRegistryTransportOptions>() ?? new();
        var runtimeWorkerLeaseOptions = builder.Configuration
            .GetSection(RuntimeWorkerLeaseOptions.SectionName)
            .Get<RuntimeWorkerLeaseOptions>() ?? new();
        runtimeWorkerLeaseOptions.Validate();
        var runtimeWorkerDispatchOptions = builder.Configuration
            .GetSection(RuntimeWorkerDispatchOptions.SectionName)
            .Get<RuntimeWorkerDispatchOptions>() ?? new();
        runtimeWorkerDispatchOptions.Validate();

        builder.Services.AddAgentstrationBootstrapHosting(bootstrapOptions, toolExecutionCapture);
        builder.Services.AddAgentstration(new AgentstrationCompositionOptions
        {
            DataDirectory = dataDirectory,
            LocalStorageRootDirectory = builder.Configuration[Agentstration.Infrastructure.Storage.LocalStorageOptions.ConfigurationKey],
            Ai = aiOptions,
            Storage = storageOptions,
            ArtifactStorageReferences = builder.Configuration.GetSection(Agentstration.Artifacts.Contracts.ArtifactStorageReferenceLimits.SectionName)
                .Get<Agentstration.Artifacts.Contracts.ArtifactStorageReferenceLimits>() ?? new(),
            StorageContent = builder.Configuration.GetSection(Agentstration.Storage.StorageContentOptions.SectionName)
                .Get<Agentstration.Storage.StorageContentOptions>() ?? new(),
            KnowledgeAccess = builder.Configuration.GetSection(Agentstration.Knowledge.KnowledgeAccessOptions.SectionName)
                .Get<Agentstration.Knowledge.KnowledgeAccessOptions>() ?? new(),
            StructuredIngestion = builder.Configuration.GetSection(Agentstration.Asc.Abstractions.AscStructuredIngestionLimits.SectionName)
                .Get<Agentstration.Asc.Abstractions.AscStructuredIngestionLimits>() ?? new(),
            DataSourceContent = builder.Configuration.GetSection(Agentstration.DataSources.DataSourceContentOptions.SectionName)
                .Get<Agentstration.DataSources.DataSourceContentOptions>() ?? new(),
            XmlContent = builder.Configuration.GetSection(Agentstration.Schemas.XmlContentOptions.SectionName)
                .Get<Agentstration.Schemas.XmlContentOptions>() ?? new(),
            FunctionContent = builder.Configuration.GetSection(Agentstration.Functions.FunctionContentOptions.SectionName)
                .Get<Agentstration.Functions.FunctionContentOptions>() ?? new(),
            FlowContent = builder.Configuration.GetSection(Agentstration.Flows.Application.FlowContentOptions.SectionName)
                .Get<Agentstration.Flows.Application.FlowContentOptions>() ?? new(),
            BootstrapContent = builder.Configuration.GetSection(Agentstration.Bootstrap.Contracts.BootstrapContentOptions.SectionName)
                .Get<Agentstration.Bootstrap.Contracts.BootstrapContentOptions>() ?? new(),
            ControlPlaneConnectionString = controlPlaneConnectionString,
            WorkPlaneConnectionString = workPlaneConnectionString,
            FlowConnectionString = flowConnectionString,
            RuntimeConnectionString = runtimeConnectionString,
            EnableHostedServices = hostedServicesEnabled,
            SourceVerificationIndex = sourceVerificationIndexOptions,
            SourceRegistryTransport = sourceRegistryTransportOptions,
            RuntimeWorkerLease = runtimeWorkerLeaseOptions,
            RuntimeWorkerDispatch = runtimeWorkerDispatchOptions
        });
        builder.Services.AddAgentstrationModelProviders(builder.Configuration, useManagedProfileResolver);
        builder.Services.AddAgentstrationModelManagement();
        builder.Services.AddAgentstrationExtensionHosting(builder.Configuration);
        builder.Services.AddAgentstrationServerPresentation(builder.Configuration, builder.Environment, apiOnlyTesting);
        builder.Services.AddAgentstrationHostIdentity(
            storageProvider, identityConnectionString, dataProtectionKeysPath, builder.Environment.IsDevelopment());
        builder.Services.AddAgentstrationWebConsole(builder.Configuration, builder.Environment);
        builder.Services.AddAgentstrationBackgroundWorkers(builder.Configuration, hostedServicesEnabled);
        var sqliteConnectionStrings = storageProvider == AgentstrationStorageProvider.Sqlite
            ? new[]
            {
                identityConnectionString,
                controlPlaneConnectionString!,
                workPlaneConnectionString!,
                flowConnectionString!,
                runtimeConnectionString!
            }
            : [];
        builder.Services.AddAgentstrationTestingCleanup(testingStorageDirectory, sqliteConnectionStrings);
        builder.Services.AddAgentstrationHostObservability(builder.Logging, builder.Configuration, openTelemetryEnabled);
        builder.Services.DeferBootstrapWorkers();
        builder.Services.AddSingleton<BootstrapStartupLifecycle>();
        builder.Services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<BootstrapStartupLifecycle>());

        return new(configuredAuthentication, genAiObservability, testingStorageDirectory, apiOnlyTesting);
    }

    internal static void ConfigureAgentstrationStandaloneHost(
        this WebApplication app,
        StandaloneHostComposition composition)
    {
        if (composition.GenAiObservability.HttpPayloadCapture.Enabled)
        {
            app.Logger.LogWarning(
                "Advanced AI HTTP payload capture is enabled with a maximum body length of {MaximumBodyLength}. Request payloads may contain sensitive data",
                composition.GenAiObservability.HttpPayloadCapture.MaximumBodyLength);
        }

        app.UseRequestLocalization();
        if (!composition.ApiOnlyTesting) app.UseMiddleware<BootstrapStartupPageMiddleware>();
        app.Use(async (context, next) =>
        {
            var startup = context.RequestServices.GetRequiredService<BootstrapStartupState>();
            var announcement = HttpMethods.IsPost(context.Request.Method)
                && string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/api/aep/enrollments/announce", StringComparison.OrdinalIgnoreCase);
            var workerProtocol = startup.WorkerCommunicationOpen
                && BootstrapAdministrationAccess.IsWorkerCommunicationEndpoint(context.GetEndpoint());
            if (!startup.IsReady && !context.Request.Path.StartsWithSegments("/health") && !announcement && !workerProtocol
                && !(startup.AdministrationReady && (BootstrapAdministrationAccess.IsAdministrationPath(context.Request.Path)
                    || BootstrapAdministrationAccess.IsInspectionRead(context.Request)
                    || BootstrapAdministrationAccess.IsLoginOrAsset(context.Request.Path)
                    || BootstrapAdministrationAccess.IsConsoleNavigation(context.Request))))
            {
                await Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                    extensions: new Dictionary<string, object?> { ["code"] = "bootstrap_initializing" }).ExecuteAsync(context);
                return;
            }
            await next(context);
        });
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseMiddleware<PrincipalResolutionMiddleware>();
        app.UseMiddleware<RequestContextMiddleware>();
        app.UseMiddleware<AepDiscoveryOperationMiddleware>();
        app.UseMiddleware<BootstrapStartupAdmissionMiddleware>();
        app.UseWhen(context => context.RequestServices.GetRequiredService<BootstrapStartupState>().IsReady
            && !context.Request.Path.StartsWithSegments("/api/bootstrap/startup")
            && context.Request.Path != "/startup/progress",
            branch => branch.UseMiddleware<StandardManagementDataMiddleware>());
        app.UseAuthorization();
        if (!composition.ApiOnlyTesting) app.UseAntiforgery();
        app.MapAgentstrationApi();
        app.MapAgentstrationCultureEndpoint().AllowAnonymous();
        if (!composition.ApiOnlyTesting)
        {
            app.MapStaticAssets().AllowAnonymous();
            app.MapRazorPages();
            app.MapRazorComponents<App>()
                .AddAdditionalAssemblies(typeof(ConsoleRouteAssembly).Assembly, typeof(MainLayout).Assembly)
                .AddInteractiveServerRenderMode()
                .RequireAuthorization(AgentstrationPolicies.Authenticated);
        }
    }

    internal static Task RunAgentstrationStandaloneHostAsync(this WebApplication app) =>
        app.Lifetime.ApplicationStarted.IsCancellationRequested ? app.WaitForShutdownAsync() : app.RunAsync();

    internal static async Task InitializeAgentstrationStandaloneHostAsync(
        this WebApplication app,
        StandaloneHostComposition composition)
    {
        var startupState = app.Services.GetRequiredService<BootstrapStartupState>();
        startupState.Begin();
        Task? hostStart = null;
        var testingDataDirectoryCleanup = composition.TestingDataDirectory is not null
            ? app.Services.GetRequiredService<TestingDataDirectoryCleanup>()
            : null;
        try
        {
            RequestContext? bootstrapContext = null;
            var startupScopes = app.Services.GetRequiredService<IRequestContextScopeFactory>();
            using (startupScopes.PushSystem())
            {
                await app.Services.GetRequiredService<IAgentstrationStorageInitializer>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<AgentManagementService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<LocalIdentityDatabaseInitializer>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<WorkItemService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<WorkPlanService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<WorkProjectService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<WorkProjectSharingService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<WorkDataImportService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<WorkUsageService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<CodingDeliveryService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<WorkTaskProviderService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<WorkplaceService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<FlowService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<FlowRunService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<RuntimeRunService>().InitializeAsync(app.Lifetime.ApplicationStopping);
                await app.Services.GetRequiredService<ResourcePlanService>().InitializeAsync(app.Lifetime.ApplicationStopping);
            }
            // Do not let the startup System execution context flow into the HTTP
            // listener or background service execution contexts.
            using (ExecutionContext.SuppressFlow())
                hostStart = Task.Run(() => app.StartAsync(app.Lifetime.ApplicationStopping), CancellationToken.None);
            var listenerStarted = app.Services.GetRequiredService<BootstrapStartupLifecycle>().ListenerStarted;
            await await Task.WhenAny(hostStart, listenerStarted);
            using (startupScopes.PushSystem())
            {
                await app.Services.GetRequiredService<IInstanceInitializationCoordinator>().RunAsync(async token =>
                {
                    await app.Services.GetRequiredService<SourceRegistryManagementService>().EnsureOfficialAsync(token);
                    if (string.Equals(composition.Authentication.Mode, ApiAuthenticationOptions.Development, StringComparison.OrdinalIgnoreCase))
                        bootstrapContext = await app.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(token);
                    await app.Services.GetRequiredService<IOperationalTopologyProvisioner>().EnsureAllAsync(token);
                    if (!app.Configuration.GetValue<bool>("Agentstration:Bootstrap:InitialBootstrapEnabled"))
                        await app.Services.GetRequiredService<IWorkspacePlatformResourceProvisioner>().EnsureAllAsync(token);
                    await BootstrapStartupRetry.ExecuteAsync(app.Services, token);
                    await app.Services.GetRequiredService<IOperationalTopologyProvisioner>().EnsureAllAsync(token);
                    if (app.Configuration.GetValue("Agentstration:Extensions:DiscoverOnStartup", false))
                        await app.Services.GetRequiredService<ExtensionSourceDiscoveryService>().DiscoverForActiveWorkspacesAsync(token);
                    await app.Services.GetRequiredService<IWorkspacePlatformResourceProvisioner>().EnsureAllAsync(token);
                    if (bootstrapContext is not null)
                        await WorkspaceStartupData.InitializeAsync(
                            app.Services,
                            bootstrapContext,
                            includeInteractiveDemo: !app.Environment.IsEnvironment("Testing"),
                            token);
                }, app.Lifetime.ApplicationStopping, runWhenReady: true);
                await app.Services.GetRequiredService<AepAutomaticEnrollmentService>().ActivateAsync(app.Lifetime.ApplicationStopping);
            }
            startupState.Complete();
            await hostStart;
        }
        catch (Exception exception)
        {
            startupState.Fail(exception);
            if (startupState.AdministrationReady && !app.Lifetime.ApplicationStopping.IsCancellationRequested)
            {
                var diagnostic = startupState.Read().Failure;
                app.Logger.LogError("Bootstrap failed ({ReasonCode}, diagnostic {DiagnosticId}). Administration remains available; readiness and execution remain disabled. Correct the configuration and restart to retry.", diagnostic?.Code, diagnostic?.DiagnosticId);
                if (hostStart is not null) await hostStart;
                return;
            }
            if (hostStart is not null)
                await app.StopAsync(CancellationToken.None);
            testingDataDirectoryCleanup?.Dispose();
            throw;
        }
    }
}
