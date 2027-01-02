using System.Security.Claims;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Aep;
using Agentstration.Asc.Server;
using Microsoft.Extensions.Options;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Extensions.Hindsight;

public sealed class HindsightSettings
{
    public string[] AllowedClients { get; set; } = [];
    public string[] AllowedHosts { get; set; } = [];
    public bool AllowPairedClient { get; set; }
    public bool AllowLoopbackWithoutTls { get; set; }
    public string BankIdentityKey { get; set; } = "";

    public bool IsValid() => AllowedClients.Length <= 32 && (AllowedClients.Length > 0 || AllowPairedClient)
        && AllowedClients.All(client => client is { Length: > 0 and <= 128 })
        && AllowedHosts is { Length: > 0 and <= 32 } && AllowedHosts.All(host => Uri.CheckHostName(host) != UriHostNameType.Unknown)
        && Convert.TryFromBase64String(BankIdentityKey, new byte[32], out var count) && count == 32;

    public bool Allows(Uri uri) => uri.IsAbsoluteUri && uri.AbsolutePath == "/" && uri.Query.Length == 0
        && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 && AllowedHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase)
        && (uri.Scheme == "https" || uri.Scheme == "http" && uri.IsLoopback && AllowLoopbackWithoutTls);

    public bool Authorizes(ClaimsPrincipal caller) => caller.Identity?.IsAuthenticated == true
        && caller.HasClaim(AepAuthenticationDefaults.PermissionClaim, AepAuthenticationDefaults.InvokePermission)
        && (AllowedClients.Contains(caller.FindFirstValue(ClaimTypes.NameIdentifier), StringComparer.Ordinal)
            || AllowPairedClient && caller.HasClaim(AepAuthenticationDefaults.PairedClientClaim, "true"));
}

public static class HindsightProgram
{
    public static Task Main(string[] args) => BuildApplication(WebApplication.CreateBuilder(args)).RunAsync();

    internal static WebApplication BuildApplication(WebApplicationBuilder builder)
    {
        builder.Services.AddOptions<HindsightSettings>().BindConfiguration("Hindsight")
            .Validate(settings => settings.IsValid(), "Hindsight requires caller and host allowlists and a stable 32-byte bank identity key.")
            .Validate(settings => !settings.AllowPairedClient || builder.Configuration["Aep:EnrollmentMode"] == nameof(AepEnrollmentMode.PairingCode),
                "Paired Hindsight clients require AEP PairingCode enrollment.")
            .ValidateOnStart();
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 100_000);
        var reflectEnabled = builder.Configuration.GetValue("Hindsight:ReflectEnabled", true);
        var retainEnabled = builder.Configuration.GetValue("Hindsight:RetainEnabled", false);
        var manifest = HindsightContracts.CreateManifest(reflectEnabled, retainEnabled);
        builder.Services.AddSingleton(manifest);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddHttpClient("hindsight", client => client.Timeout = TimeSpan.FromSeconds(25)).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        builder.Services.AddHttpClient("hindsight-secret", client => client.Timeout = TimeSpan.FromSeconds(5)).RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        builder.Services.AddAgentstrationAep(options =>
        {
            options.Extension = HindsightContracts.Identity;
            foreach (var capability in HindsightContracts.Capabilities) options.Capabilities[capability.Key] = capability.Value;
            options.Capabilities[AepDeclarativeCatalogueProtocol.StorageTypesCapability] = new(AepDeclarativeCatalogueProtocol.Version);
            options.Capabilities[AepDeclarativeCatalogueProtocol.ConnectedServiceTypesCapability] = new(AepDeclarativeCatalogueProtocol.Version);
            options.ConnectedServiceTypes.Add(HindsightContracts.Service);
            options.StorageTypes.Add(HindsightContracts.Storage);
            foreach (var store in manifest.Contributions.StoreTypes!) options.StoreTypes.Add(store);
            foreach (var tool in manifest.Contributions.Tools!) options.Tools.Add(tool);
            options.McpServers.Add(new(HindsightContracts.Server, HindsightContracts.ServerPath));
        });
        builder.Services.AddDeclarativeCatalogue(HindsightCatalogue.Types());
        builder.Services.AddDeclarativeCatalogue(HindsightCatalogue.ScopedTypes());
        builder.Services.AddDeclarativeCatalogue(HindsightCatalogue.Connection());
        if (retainEnabled) builder.Services.AddDeclarativeCatalogue(HindsightCatalogue.Memory());
        builder.Services.AddDeclarativeCatalogue(HindsightCatalogue.Recall());
        if (reflectEnabled) builder.Services.AddDeclarativeCatalogue(HindsightCatalogue.Reflect());
        builder.Services.AddAepEnrollmentAuthentication(builder.Configuration);
        builder.Services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<HindsightSettings>>();
            return new AscAepOperationBindings(manifest, (_, caller, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                return ValueTask.FromResult(options.Value.Authorizes(caller));
            }, sp.GetRequiredService<IHttpContextAccessor>(), sp.GetRequiredService<TimeProvider>());
        });
        builder.Services.AddSingleton<AscAepBusinessOperationServer>();
        builder.Services.AddSingleton<HindsightBankClient>();
        builder.Services.AddSingleton<HindsightMcp>();
        builder.Services.AddMcpServer().WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithListToolsHandler((request, ct) => request.Services!.GetRequiredService<HindsightMcp>().ListAsync(request, ct))
            .WithCallToolHandler((request, ct) => request.Services!.GetRequiredService<HindsightMcp>().CallAsync(request, ct));
        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAgentstrationAep();
        app.MapAscAepBindings();
        app.MapMcp(HindsightContracts.ServerPath).RequireAuthorization(AepAuthenticationDefaults.Policy);
        return app;
    }
}

internal sealed class HindsightMcp(AscAepOperationBindings bindings, AscAepBusinessOperationServer business,
    HindsightBankClient bank, TimeProvider clock, IOptions<HindsightSettings> options, AepManifest manifest)
{
    private static IReadOnlyList<AepStorageOperationBinding> Lifecycle =>
        HindsightContracts.Store.Versions.Single().Profiles.Single().Operations;
    private readonly IReadOnlyList<AepStorageOperationBinding> native = HindsightContracts.NativeOperations(manifest);

    public async ValueTask<ListToolsResult> ListAsync(RequestContext<ListToolsRequestParams> request, CancellationToken ct)
    {
        if (request.User is not { } caller || !options.Value.Authorizes(caller))
            return new() { Tools = [] };
        var grant = await bindings.FindGrantedOperationAsync(caller, HindsightContracts.Server, ct);
        var routes = grant?.Request.OperationSelection?.Use == AepStorageOperationUse.StoreLifecycle
            ? Lifecycle.Where(mapping => mapping.Mcp == grant.Mapping.Mcp) : native;
        return new()
        {
            Tools = routes.Select(mapping => new Tool
            {
                Name = mapping.Mcp.Tool,
                InputSchema = mapping.Input.Schema,
                OutputSchema = mapping.Output.Schema,
                Description = HindsightContracts.Tools.SingleOrDefault(tool => tool.Mcp == mapping.Mcp)?.DisplayName
            }).ToList()
        };
    }

    public ValueTask<CallToolResult> CallAsync(RequestContext<CallToolRequestParams> request, CancellationToken ct)
    {
        if (Lifecycle.Any(mapping => mapping.Mcp.Tool == request.Params?.Name))
            return LifecycleServer(request).CallToolAsync(request, ct);
        return business.CallToolAsync(request, HindsightContracts.Server, AepStorageOperationUse.StoreUse,
            (authorized, arguments, token) => authorized.Mapping.Operation == HindsightContracts.Retain
                ? bank.RetainAsync(authorized.Request, arguments, token)
                : bank.ReadAsync(authorized.Request, arguments, token), ct);
    }

    private AscStoreLifecycleServer LifecycleServer(RequestContext<CallToolRequestParams> request)
    {
        AepStorageBindingRequest? authorized = null;
        return new(Lifecycle.Select(mapping => new AscStoreLifecycleRoute(mapping.Operation, mapping.Mcp.Tool,
            (_, token) => mapping.Operation == AscStoreLifecycle.Ensure ? bank.EnsureAsync(authorized!, token) : bank.InspectAsync(authorized!, token))),
            async (_, token) =>
            {
                var call = await bindings.ResolveCallAsync(request, HindsightContracts.Server, AepStorageOperationUse.StoreLifecycle, token);
                authorized = call.Request;
                var selection = authorized.OperationSelection!;
                var target = selection.Target!;
                return new(new(target.InstallationUid, target.OwningScope, target.StoreUid), selection.Operation,
                    target.ConfigurationDigest, target.Options, authorized.AuthorizationRevision, authorized.ExpiresAt, target.Locator);
            }, clock);
    }
}
