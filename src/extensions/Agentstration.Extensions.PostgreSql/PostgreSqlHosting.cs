using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Aep;
using Agentstration.Asc.Server;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using Npgsql;

namespace Agentstration.Extensions.PostgreSql;

public sealed class PostgreSqlOptions
{
    public string[] AllowedClients { get; set; } = [];
    public bool AllowPairedClient { get; set; }
    public bool ProvisionSchema { get; set; }
    public bool AllowLoopbackWithoutTls { get; set; }
    public string[] AllowedHostsWithoutTls { get; set; } = [];
    public bool Enabled { get; set; } = true;
    public int ConnectionTimeoutSeconds { get; set; } = 10;
    public int CommandTimeoutSeconds { get; set; } = 10;
    public int ProvisioningCommandTimeoutSeconds { get; set; } = 30;
    public int MaximumPoolSize { get; set; } = 4;
    public TimeSpan SecretRequestTimeout { get; set; } = TimeSpan.FromSeconds(10);
    public bool AllowsUnencryptedConnection(string host) =>
        (AllowLoopbackWithoutTls && (host is "localhost" or "127.0.0.1" or "::1"))
        || AllowedHostsWithoutTls.Contains(host, StringComparer.OrdinalIgnoreCase);
    public bool Authorizes(ClaimsPrincipal? caller) => Enabled && caller?.Identity?.IsAuthenticated == true
        && caller.HasClaim(AepAuthenticationDefaults.PermissionClaim, AepAuthenticationDefaults.InvokePermission)
        && (AllowedClients.Contains(caller.FindFirstValue(ClaimTypes.NameIdentifier), StringComparer.Ordinal)
            || AllowPairedClient && caller.HasClaim(AepAuthenticationDefaults.PairedClientClaim, "true"));
}

public sealed class PostgreSqlBindingFactory(IOptionsMonitor<PostgreSqlOptions> options,
    IHttpClientFactory clients, TimeProvider? timeProvider = null, AscStructuredIngestionLimits? limits = null) : IAscDocumentAepBindingFactory
{
    private readonly AscStructuredIngestionLimits operationLimits = limits ?? new();
    public IReadOnlyList<AepStorageTypeContribution> Contributions => PostgreSqlStorageTypes.Contributions;
    public async ValueTask<AscDocumentBinding> CreateAsync(AepStorageBindingRequest request, ClaimsPrincipal caller, CancellationToken ct)
    {
        AscValidation.Require(options.CurrentValue.Authorizes(caller), "forbidden", "The PostgreSQL caller is not authorized.");
        AscValidation.Require(request.Configuration.ValueKind == JsonValueKind.Object && !request.Configuration.EnumerateObject().Any(),
            "invalid_request", "JSONB physical layout is owned by the provider.");
        var store = AscValidation.Parse<AscStoreRef>(request.Store);
        var requested = AscValidation.Parse<AscDocumentPolicy>(request.DatasetRule);
        var model = request.ModelBinding is { } definition ? AscValidation.Parse<AscModelBinding>(definition) : null;
        var selection = request.DocumentSelection is { } exact ? AscValidation.Parse<AscDocumentSelection>(exact) : new(requested.Collection);
        var envelope = AscValidation.Parse<PostgreSqlDocumentEnvelope>(request.Envelope).For(requested.Collection, operationLimits);
        var policy = AscDocumentValidation.Intersect(envelope, requested);
        JsonElement? schema = null;
        if (model is not null)
        {
            AscStructuredEvidence.ValidateBinding(model, selection, limits);
            policy = policy with { Put = false, Delete = false };
        }
        else
        {
            var declarations = AscValidation.Parse<AscDocumentCollectionDeclaration[]>(request.DocumentCollections!.Value);
            AscValidation.Require(declarations.Length is > 0 and <= 32 && declarations.Select(c => c.Id).Distinct(StringComparer.Ordinal).Count() == declarations.Length,
                "invalid_request", "Invalid logical collection declarations.");
            var collection = declarations.SingleOrDefault(c => c.Id == requested.Collection)
                ?? throw new AscException("forbidden", "The requested collection is not configured.");
            DocumentModel.ValidateSchema(collection.Schema, limits: operationLimits);
            schema = collection.Schema;
            policy = AscDocumentValidation.Intersect(policy, collection.Policy);
        }
        policy = operationLimits.BoundPolicy(policy);
        AscDocumentValidation.Policy(policy, operationLimits);
        using var http = clients.CreateClient("postgresql-secret-access");
        var values = new AepValueResolver(request.Connection, http);
        async Task<string> Text(string name)
        {
            try
            {
                using var value = await values.ResolveAsync(name, ct);
                var text = value.ReadString();
                AscValidation.Require(text is { Length: > 0 and <= 4096 } && !text.Any(char.IsControl), "invalid_request", "Invalid connection value.");
                return text;
            }
            catch (AepProtocolException) when (name == "password")
            {
                throw PostgreSqlDocumentFailure.Diagnostic("backend_secret_unavailable", "The protected PostgreSQL password could not be resolved.");
            }
            catch (HttpRequestException) when (name == "password")
            {
                throw PostgreSqlDocumentFailure.Diagnostic("backend_secret_unavailable", "The protected PostgreSQL password endpoint could not be reached.");
            }
        }
        var host = await Text("host"); var database = await Text("database"); var username = await Text("username"); var password = await Text("password");
        var portBinding = request.Connection.Single(v => v.RequirementId == "port");
        AscValidation.Require(portBinding.InlineValue is { ValueKind: JsonValueKind.Number } portValue && portValue.TryGetInt32(out var port) && port is > 0 and <= 65535,
            "invalid_request", "A typed PostgreSQL port is required.");
        var settings = options.CurrentValue;
        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = portBinding.InlineValue!.Value.GetInt32(),
            Database = database,
            Username = username,
            Password = password,
            SslMode = options.CurrentValue.AllowsUnencryptedConnection(host) ? SslMode.Disable : SslMode.VerifyFull,
            MaxPoolSize = settings.MaximumPoolSize,
            MinPoolSize = 0,
            Timeout = settings.ConnectionTimeoutSeconds,
            CommandTimeout = settings.CommandTimeoutSeconds,
            IncludeErrorDetail = false,
            ApplicationName = "Agentstration ASC JSONB"
        };
        var provider = model is null
            ? new PostgreSqlDocumentProvider(connection.ConnectionString, schema!.Value, timeProvider, operationLimits, settings)
            : new PostgreSqlDocumentProvider(connection.ConnectionString, model, timeProvider, operationLimits, settings);
        if (options.CurrentValue.ProvisionSchema) await provider.InitializeAsync(ct);
        var subject = caller.FindFirstValue(ClaimTypes.NameIdentifier)!;
        return new(store, policy, provider, (call, token) =>
        {
            token.ThrowIfCancellationRequested();
            AscValidation.Require(options.CurrentValue.Authorizes(call.User) && call.User!.FindFirstValue(ClaimTypes.NameIdentifier) == subject,
                "forbidden", "The caller is no longer authorized.");
            return ValueTask.FromResult(new AscDocumentContext(store, selection, subject, "postgresql-grant-v1", policy));
        })
        { ModelBinding = model };
    }
}

public static class PostgreSqlHosting
{
    public static IServiceCollection AddPostgreSqlDocuments(this IServiceCollection services, IConfiguration configuration)
    {
        var limits = configuration.GetSection(AscStructuredIngestionLimits.SectionName).Get<AscStructuredIngestionLimits>() ?? new();
        limits.Validate();
        services.AddSingleton(limits);
        services.Configure<Microsoft.AspNetCore.Server.Kestrel.Core.KestrelServerOptions>(o => o.Limits.MaxRequestBodySize = limits.MaximumRequestBytes);
        services.AddOptions<PostgreSqlOptions>().BindConfiguration("PostgreSqlDocuments")
            .Validate(o => o.AllowedHostsWithoutTls is { Length: <= 32 } hosts
                && hosts.All(host => host is { Length: > 0 and <= 253 }
                    && Uri.CheckHostName(host) != UriHostNameType.Unknown), "Non-TLS PostgreSQL hosts must be explicit host names or IP addresses.")
            .Validate(o => o.AllowedClients.Length <= 32 && o.AllowedClients.All(c => c.Length is > 0 and <= 128)
                && (o.AllowedClients.Length > 0 || o.AllowPairedClient), "An explicit PostgreSQL AEP caller is required.")
            .Validate(o => o.ConnectionTimeoutSeconds > 0 && o.CommandTimeoutSeconds > 0 && o.ProvisioningCommandTimeoutSeconds > 0
                && o.MaximumPoolSize > 0 && o.SecretRequestTimeout > TimeSpan.Zero
                && o.SecretRequestTimeout.TotalMilliseconds <= int.MaxValue, "PostgreSQL timeouts and pool size require positive supported values.")
            .Validate(o => !o.AllowPairedClient || string.Equals(configuration["Aep:EnrollmentMode"], nameof(AepEnrollmentMode.PairingCode), StringComparison.OrdinalIgnoreCase),
                "Paired PostgreSQL callers require AEP PairingCode enrollment.").ValidateOnStart();
        services.AddSingleton(TimeProvider.System); services.AddHttpContextAccessor();
        services.AddHttpClient("postgresql-secret-access", (provider, client) =>
            client.Timeout = provider.GetRequiredService<IOptionsMonitor<PostgreSqlOptions>>().CurrentValue.SecretRequestTimeout)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<IAscDocumentAepBindingFactory, PostgreSqlBindingFactory>();
        services.AddAgentstrationAep(o =>
        {
            var version = typeof(PostgreSqlHosting).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
                ?? throw new InvalidOperationException("The PostgreSQL extension version is required.");
            o.Extension = new(PostgreSqlStorageTypes.ExtensionId, "PostgreSQL structured storage", version);
            o.Capabilities[AepCapabilityNames.BoundValues] = new(AepProtocol.BoundValuesCapabilityVersion);
            o.Capabilities[AepDeclarativeCatalogueProtocol.StorageTypesCapability] = new(AepDeclarativeCatalogueProtocol.Version);
            o.Capabilities[AepDeclarativeCatalogueProtocol.ConnectedServiceTypesCapability] = new(AepDeclarativeCatalogueProtocol.Version);
            o.Capabilities[AepCapabilityNames.SecretAccess] = new(AepProtocol.SecretAccessVersion);
            o.McpServers.Add(new("documents", "/mcp"));
            foreach (var type in PostgreSqlStorageTypes.Contributions) o.StorageTypes.Add(type);
            o.StoreTypes.Add(PostgreSqlStorageTypes.StoreType);
            o.ConnectedServiceTypes.Add(PostgreSqlConnectedServiceType.Contribution);
        });
        services.AddDeclarativeCatalogue(PostgreSqlCatalogue.Types());
        services.AddDeclarativeCatalogue(PostgreSqlCatalogue.ScopedTypes());
        services.AddAepEnrollmentAuthentication(configuration);
        services.AddSingleton(sp => new AscDocumentAepBindings(sp.GetRequiredService<IAscDocumentAepBindingFactory>(),
            sp.GetRequiredService<IHttpContextAccessor>(), caller => sp.GetRequiredService<IOptionsMonitor<PostgreSqlOptions>>().CurrentValue.Authorizes(caller),
            sp.GetRequiredService<TimeProvider>(), limits));
        services.AddSingleton(sp => new AscDocumentServer(sp.GetRequiredService<AscDocumentAepBindings>().ResolveAsync,
            sp.GetRequiredService<TimeProvider>(), ingestionLimits: limits));
        services.AddMcpServer().WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless)
            .WithListToolsHandler((r, ct) => r.Services!.GetRequiredService<AscDocumentServer>().ListToolsAsync(r, ct))
            .WithCallToolHandler((r, ct) => r.Services!.GetRequiredService<AscDocumentServer>().CallToolAsync(r, ct));
        return services;
    }
    public static WebApplication MapPostgreSqlDocuments(this WebApplication app)
    {
        app.UseAuthentication(); app.UseAuthorization(); app.MapAgentstrationAep(); app.MapAscDocumentAepBindings();
        var limits = app.Services.GetRequiredService<AscStructuredIngestionLimits>();
        app.MapMcp("/mcp").WithMetadata(new RequestSizeLimitAttribute(limits.MaximumIngestionRequestBytes))
            .RequireAuthorization(AepAuthenticationDefaults.Policy);
        return app;
    }
}

public static class PostgreSqlProgram
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        builder.Services.AddPostgreSqlDocuments(builder.Configuration);
        var app = builder.Build(); app.MapPostgreSqlDocuments(); await app.RunAsync();
    }
}
