using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Aep;
using Agentstration.Asc.Client;
using Agentstration.Asc.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Agentstration.Asc.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class AepStoreOperationIntegrationTests
{
    private const string Server = "protected-storage";
    private const string CoreLifecycle = "fixture.store.lifecycle";
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    private static readonly JsonElement EmptySchema = JsonSerializer.SerializeToElement(new { type = "object", additionalProperties = false });
    private static readonly AepConfiguredStoragePin Storage = new("/workspace/fixtures",
        new("10000000-0000-0000-0000-000000000001"), 1, "sha256:" + new string('a', 64));
    private static readonly AepStoreOperationTarget Store = new(new("10000000-0000-0000-0000-000000000002"),
        Storage.OwningScope, new("10000000-0000-0000-0000-000000000003"), AscStoreLifecycle.ConfigurationDigest(Empty), Empty);
    private static readonly AepStorageOperationBinding Native = new("read", new(Server, "native_read"),
        AscContract.McpProtocolVersion, AepStorageOperationSchema.From(EmptySchema), AepStorageOperationSchema.From(EmptySchema), []);
    private static readonly AepStorageOperationBinding Recall = new("recall", new(Server, "bank_recall"),
        AscContract.McpProtocolVersion, AepStorageOperationSchema.From(JsonSerializer.SerializeToElement(new
        {
            type = "object",
            properties = new { storeUid = new { type = "string" } },
            required = new[] { "storeUid" },
            additionalProperties = false
        })), AepStorageOperationSchema.From(EmptySchema), [new("/storeUid", "target", "Store")]);
    private static readonly AepStorageOperationBinding Ensure = new(AscStoreLifecycle.Ensure, new(Server, "bank_ensure"),
        AscContract.McpProtocolVersion, AepStorageOperationSchema.From(AscSchemas.StoreLifecycleInput(AscStoreLifecycle.Ensure)),
        AepStorageOperationSchema.From(AscSchemas.StoreLifecycleOutput(AscStoreLifecycle.Ensure)), []);
    private static readonly AepStorageTypeVersion Backend = new("1.0.0", AepSchemaDigest.Compute(EmptySchema), EmptySchema,
        AepSchemaDigest.Compute(EmptySchema), EmptySchema, false, [], new(false, false, false, false), new(1, 1, 1), null)
    { NativeOperations = [Native] };
    private static readonly AepStoreTypeVersion Bank = new("1.0.0", AepSchemaDigest.Compute(EmptySchema), EmptySchema,
        [new("backend", Backend.Version, AepStorageProtocol.Digest(Backend))],
        [new(AscStoreLifecycle.Profile, "1.0.0", AscContract.Identity, AscContract.Version, [Ensure])], [Recall]);
    private static readonly AepStoreTypePin BankPin = new("bank", Bank.Version, AepStoreTypeProtocol.Digest(Bank));

    [TestMethod]
    public async Task DiscoveryAndProtectedExchangeSeparateNativeStorageStoreUseAndLifecycle()
    {
        await using var host = await Host.StartAsync();
        using var http = host.CreateClient();
        var descriptor = await http.GetFromJsonAsync<AepManifest>(AepProtocol.DiscoveryPath, AepProtocol.JsonOptions);
        Assert.IsNotNull(descriptor);
        Assert.IsNull(descriptor.Contributions.StorageTypes!.Single().Versions.Single().Asc);
        Assert.AreEqual(BankPin.Id, descriptor.Contributions.StoreTypes!.Single().Id);
        Assert.IsFalse((descriptor.Contributions.Tools ?? []).Any());
        var direct = await LeaseAsync(http, host.Request(AepStorageOperationUse.DirectStorage));
        using var directHttp = host.CreateClient(direct.Token);
        await using var native = await ConnectAsync(directHttp);
        Assert.AreEqual(false, (await native.CallToolAsync("native_read", arguments: new Dictionary<string, object?>())).IsError);
        Assert.AreEqual(true, (await native.CallToolAsync("bank_ensure", new Dictionary<string, object?> { ["requestId"] = "denied" })).IsError);
        Assert.AreEqual(0, host.AllocationCalls);

        using var disallowed = await http.PostAsJsonAsync(AepStorageProtocol.BindingPath,
            host.Request(AepStorageOperationUse.StoreLifecycle), AepProtocol.JsonOptions);
        Assert.AreEqual(HttpStatusCode.Forbidden, disallowed.StatusCode);
        using var elevated = host.CreateClient(core: true);
        var lifecycle = await LeaseAsync(elevated, host.Request(AepStorageOperationUse.StoreLifecycle));
        using var leaseHttp = host.CreateClient(lifecycle.Token, core: true);
        await using var peer = await ConnectAsync(leaseHttp);
        var client = new AscStoreLifecycleClient(peer, new(Store.InstallationUid, Store.OwningScope, Store.StoreUid), Store.ConfigurationDigest);
        var ready = await client.InvokeAsync(AscStoreLifecycle.Ensure, "bank_ensure", new("allocate"));
        Assert.AreEqual(AscStoreLifecycleStatus.Ready, ready.Status);
        Assert.AreEqual(1, host.AllocationCalls);
        Assert.AreEqual(true, (await peer.CallToolAsync("native_read", new Dictionary<string, object?>())).IsError);
    }

    [TestMethod]
    public async Task NativeOnlyExtensionDiscoversAndExecutesWithoutStoreType()
    {
        await using var host = await Host.StartAsync(includeStoreType: false);
        using var http = host.CreateClient();
        var descriptor = await http.GetFromJsonAsync<AepManifest>(AepProtocol.DiscoveryPath, AepProtocol.JsonOptions);
        Assert.IsNotNull(descriptor);
        Assert.IsNull(descriptor.Contributions.StoreTypes);
        Assert.IsNull(descriptor.Contributions.StorageTypes!.Single().Versions.Single().Asc);
        var lease = await LeaseAsync(http, host.Request(AepStorageOperationUse.DirectStorage));
        using var attached = host.CreateClient(lease.Token);
        await using var peer = await ConnectAsync(attached);
        Assert.AreEqual(false, (await peer.CallToolAsync(Native.Mcp.Tool, new Dictionary<string, object?>())).IsError);
        Assert.AreEqual(true, (await peer.CallToolAsync(Ensure.Mcp.Tool,
            new Dictionary<string, object?> { ["requestId"] = "denied" })).IsError);
    }

    [TestMethod]
    public async Task StoreLeaseRejectsSubstitutionAnotherCallerRevocationAndExpiry()
    {
        await using var host = await Host.StartAsync();
        using var http = host.CreateClient();
        var request = host.Request(AepStorageOperationUse.StoreUse);
        using (var invalid = await http.PostAsJsonAsync(AepStorageProtocol.BindingPath, request with
        {
            OperationSelection = request.OperationSelection! with { Target = Store with { StoreUid = Storage.StorageUid } }
        }, AepProtocol.JsonOptions))
            Assert.AreEqual(HttpStatusCode.Forbidden, invalid.StatusCode);
        using (var invalid = await http.PostAsJsonAsync(AepStorageProtocol.BindingPath, request with
        {
            OperationSelection = request.OperationSelection! with { Storage = Storage with { Generation = 2 } }
        }, AepProtocol.JsonOptions))
            Assert.AreEqual(HttpStatusCode.Forbidden, invalid.StatusCode);
        var bound = await LeaseAsync(http, request);
        using var attached = host.CreateClient(bound.Token);
        await using var peer = await ConnectAsync(attached);
        var call = new Dictionary<string, object?> { ["storeUid"] = Store.StoreUid };
        Assert.AreEqual(false, (await peer.CallToolAsync("bank_recall", call)).IsError);
        Assert.AreEqual(true, (await peer.CallToolAsync("bank_recall",
            new Dictionary<string, object?> { ["storeUid"] = Storage.StorageUid })).IsError);
        using var other = host.CreateClient(bound.Token, core: true);
        await using var otherPeer = await ConnectAsync(other);
        Assert.AreEqual(true, (await otherPeer.CallToolAsync("bank_recall", call)).IsError);
        using (var revoked = await attached.DeleteAsync(AepStorageProtocol.BindingPath))
            Assert.AreEqual(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.AreEqual(true, (await peer.CallToolAsync("bank_recall", call)).IsError);
        var replacement = await LeaseAsync(http, host.Request(AepStorageOperationUse.StoreUse));
        using var expired = host.CreateClient(replacement.Token);
        await using var expiredPeer = await ConnectAsync(expired);
        host.Clock.Now += TimeSpan.FromSeconds(31);
        Assert.AreEqual(true, (await expiredPeer.CallToolAsync("bank_recall", call)).IsError);
        Assert.AreEqual(1, host.BusinessCalls);
    }

    private static async Task<AepStorageBindingLease> LeaseAsync(HttpClient client, AepStorageBindingRequest request)
    {
        using var response = await client.PostAsJsonAsync(AepStorageProtocol.BindingPath, request, AepProtocol.JsonOptions);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AepStorageBindingLease>(AepProtocol.JsonOptions))!;
    }

    private static Task<McpClient> ConnectAsync(HttpClient http) => McpClient.CreateAsync(new HttpClientTransport(
        new() { Endpoint = new Uri(http.BaseAddress!, "/mcp") }, http), new() { ProtocolVersion = AscContract.McpProtocolVersion });

    private sealed class Host : IAsyncDisposable
    {
        private readonly AepIssuedStaticBearerCredential reader = AepStaticBearerCredentials.Generate("fixture-reader");
        private readonly AepIssuedStaticBearerCredential core = AepStaticBearerCredentials.Generate("fixture-core");
        private WebApplication app = null!;
        private int allocationCalls;
        private int businessCalls;
        public int AllocationCalls => Volatile.Read(ref allocationCalls);
        public int BusinessCalls => Volatile.Read(ref businessCalls);
        public AscTestHost.TestClock Clock { get; } = new();

        public static async Task<Host> StartAsync(bool includeStoreType = true)
        {
            var host = new Host();
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            var storage = new AepStorageTypeContribution("backend", "Backend", Backend.Version, [Backend]);
            var bank = new AepStoreTypeContribution(BankPin.Id, "Bank", Bank.Version, [Bank]);
            var identity = new AepExtensionIdentity("fixture-storage", "Fixture Storage", "1.0.0");
            builder.Services.AddAep(options =>
            {
                options.Extension = identity;
                options.StorageTypes.Add(storage);
                if (includeStoreType) options.StoreTypes.Add(bank);
                options.McpServers.Add(new(Server, "/mcp"));
            });
            builder.Services.AddAepStaticBearerAuthentication(options =>
            {
                options.AddToken(host.reader.TokenId, host.reader.ClientId, host.reader.AccessToken);
                options.AddToken(host.core.TokenId, host.core.ClientId, host.core.AccessToken,
                    AepAuthenticationDefaults.InvokePermission, CoreLifecycle);
            });
            builder.Services.AddHttpContextAccessor();
            var capabilities = new Dictionary<string, AepCapabilityDescriptor>
            {
                [AepStorageProtocol.Capability] = new(AepStorageProtocol.Version)
            };
            if (includeStoreType) capabilities[AepStoreTypeProtocol.Capability] = new(AepStoreTypeProtocol.Version);
            var manifest = new AepManifest(AepProtocol.Version, identity, capabilities,
                new([], StorageTypes: [storage], StoreTypes: includeStoreType ? [bank] : null), new([new(Server, "/mcp")]));
            builder.Services.AddSingleton(services => new AscAepOperationBindings(manifest, Authorize,
                services.GetRequiredService<IHttpContextAccessor>(), host.Clock));
            builder.Services.AddSingleton(services => new AscAepBusinessOperationServer(
                services.GetRequiredService<AscAepOperationBindings>(), host.Clock));
            builder.Services.AddSingleton(services => new AscStoreLifecycleServer([new(Ensure.Operation, Ensure.Mcp.Tool,
                (binding, _) =>
                {
                    if (binding.Target.StoreUid != Store.StoreUid)
                        return ValueTask.FromResult(new AscStoreLifecycleResult(AscStoreLifecycleStatus.Conflict));
                    Interlocked.Increment(ref host.allocationCalls);
                    return ValueTask.FromResult(new AscStoreLifecycleResult(AscStoreLifecycleStatus.Ready));
                })], (request, ct) => services.GetRequiredService<AscAepOperationBindings>().ResolveLifecycleAsync(request, Server, ct),
                host.Clock));
            builder.Services.AddMcpServer().WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
                .WithListToolsHandler((request, _) => ValueTask.FromResult(new ListToolsResult
                {
                    Tools = [.. (includeStoreType ? request.Services!.GetRequiredService<AscStoreLifecycleServer>().DescribeTools() : []),
                        .. (includeStoreType ? new[] { Native, Recall } : [Native]).Select(mapping => new Tool
                        {
                            Name = mapping.Mcp.Tool, InputSchema = mapping.Input.Schema, OutputSchema = mapping.Output.Schema
                        })]
                }))
                .WithCallToolHandler((request, ct) => request.Params!.Name == Ensure.Mcp.Tool
                    ? request.Services!.GetRequiredService<AscStoreLifecycleServer>().CallToolAsync(request, ct)
                    : request.Services!.GetRequiredService<AscAepBusinessOperationServer>().CallToolAsync(request, Server,
                        request.Params.Name == Native.Mcp.Tool ? AepStorageOperationUse.DirectStorage : AepStorageOperationUse.StoreUse,
                        (operation, _, _) =>
                        {
                            Assert.AreEqual(Storage, operation.Request.OperationSelection!.Storage);
                            Interlocked.Increment(ref host.businessCalls);
                            return ValueTask.FromResult(Empty);
                        }, ct));
            host.app = builder.Build();
            host.app.UseAuthentication();
            host.app.UseAuthorization();
            host.app.MapAep();
            host.app.MapAscAepBindings();
            host.app.MapMcp("/mcp").RequireAuthorization(AepAuthenticationDefaults.Policy);
            await host.app.StartAsync();
            return host;
        }

        public HttpClient CreateClient(string? lease = null, bool core = false)
        {
            var client = app.GetTestClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
                (core ? this.core : reader).AccessToken);
            if (lease is not null) client.DefaultRequestHeaders.Add(AepStorageProtocol.BindingHeader, lease);
            return client;
        }

        public AepStorageBindingRequest Request(AepStorageOperationUse use)
        {
            var operation = use switch
            {
                AepStorageOperationUse.DirectStorage => new AepStorageOperationSelection(use, Storage, Native.Operation, Server, Native.Mcp.Tool),
                AepStorageOperationUse.StoreUse => new(use, Storage, Recall.Operation, Server, Recall.Mcp.Tool, BankPin, Store),
                _ => new(use, Storage, Ensure.Operation, Server, Ensure.Mcp.Tool, BankPin, Store, AscStoreLifecycle.Profile, "1.0.0")
            };
            return new("backend", Backend.Version, AepStorageProtocol.Digest(Backend), Empty, [], Empty, Empty, Empty,
                new string('b', 64), Clock.GetUtcNow().AddSeconds(30))
            { OperationSelection = operation };
        }

        private static ValueTask<bool> Authorize(AepStorageBindingRequest request, ClaimsPrincipal caller, CancellationToken ct)
        {
            var selection = request.OperationSelection!;
            return ValueTask.FromResult(selection.Storage == Storage
                && (selection.Target is null || selection.Target.StoreUid == Store.StoreUid && selection.Target.OwningScope == Store.OwningScope)
                && (selection.Use != AepStorageOperationUse.StoreLifecycle
                    || caller.HasClaim(AepAuthenticationDefaults.PermissionClaim, CoreLifecycle)));
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }
}
