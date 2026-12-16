using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Asc.Abstractions;
using Agentstration.Asc.Aep;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Agentstration.Extensions.Hindsight.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class HindsightBankClientTests
{
    [TestMethod]
    public void ManifestDistinguishesStoreLifecycleFromBusinessTools()
    {
        Assert.IsEmpty(AepDescriptorValidator.Validate(HindsightContracts.Manifest));
        var storage = HindsightContracts.Storage.Versions.Single();
        Assert.IsNull(storage.Asc);
        var bank = HindsightContracts.Store.Versions.Single();
        CollectionAssert.AreEquivalent(new[] { AscStoreLifecycle.Ensure, AscStoreLifecycle.Inspect },
            bank.Profiles.Single().Operations.Select(operation => operation.Operation).ToArray());
        Assert.IsTrue(bank.NativeOperations.All(operation => operation.ProtectedInputs.Single() == new AepStorageProtectedInput("/storeUid", "target", "Store")));
    }

    [TestMethod]
    public void NoLlmManifestAdvertisesOnlyRecallAndKeepsItsOwnStoreTypeVersion()
    {
        var manifest = HindsightContracts.CreateManifest(reflectEnabled: false);
        Assert.IsEmpty(AepDescriptorValidator.Validate(manifest));
        Assert.AreEqual(HindsightContracts.Recall, manifest.Contributions.Tools!.Single().Id);
        var store = manifest.Contributions.StoreTypes!.Single();
        Assert.AreEqual(HindsightContracts.RecallStoreTypeId, store.Id);
        Assert.AreEqual(HindsightContracts.Recall, store.Versions.Single().NativeOperations.Single().Operation);
        var withLlm = HindsightContracts.CreateManifest(reflectEnabled: true);
        var retained = withLlm.Contributions.StoreTypes!.Single(type => type.Id == store.Id);
        Assert.AreEqual(AepStoreTypeProtocol.Digest(store.Versions.Single()), AepStoreTypeProtocol.Digest(retained.Versions.Single()));
        CollectionAssert.AreEquivalent(new[] { HindsightContracts.Recall, HindsightContracts.Reflect },
            withLlm.Contributions.Tools!.Select(tool => tool.Id).ToArray());
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task LifecycleDiscoveryRequiresAnExactProtectedBinding(bool reflectEnabled)
    {
        const string subject = "fixture-core";
        var options = Options.Create(new HindsightSettings { AllowedClients = [subject] });
        var caller = new ClaimsPrincipal(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, subject), new(AepAuthenticationDefaults.PermissionClaim, AepAuthenticationDefaults.InvokePermission)], "fixture"));
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var manifest = HindsightContracts.CreateManifest(reflectEnabled);
        var bindings = new AscAepOperationBindings(manifest, (_, _, _) => ValueTask.FromResult(true),
            http, TimeProvider.System);
        var hindsight = new HindsightMcp(bindings, new(bindings, TimeProvider.System), null!, TimeProvider.System, options, manifest);
        await using var peer = McpServer.Create(new StreamServerTransport(Stream.Null, Stream.Null), new());
        var listing = new RequestContext<ListToolsRequestParams>(peer, new JsonRpcRequest { Method = "tools/list" }, new()) { User = caller };
        var ordinary = await hindsight.ListAsync(listing, default);
        var expectedTools = reflectEnabled ? new[] { HindsightContracts.Recall, HindsightContracts.Reflect } : [HindsightContracts.Recall];
        CollectionAssert.AreEquivalent(expectedTools, ordinary.Tools.Select(tool => tool.Name).ToArray());

        var request = Request();
        var storeType = manifest.Contributions.StoreTypes!.First();
        var type = storeType.Versions.Single();
        request = request with
        {
            Connection = [request.Connection[0], AepBoundValue.Secured("token", new(
                AepProtocol.SecretAccessVersion, new Uri("https://core.example/redeem"), HindsightContracts.Identity.Id,
                "token", "fixture-execution", "fixture-grant"))],
            OperationSelection = request.OperationSelection! with
            {
                Storage = request.OperationSelection!.Storage with { BindingDigest = "sha256:" + new string('a', 64) },
                StoreType = new(storeType.Id, type.Version, AepStoreTypeProtocol.Digest(type)),
                Profile = AscStoreLifecycle.Profile,
                ProfileVersion = "1.0.0"
            }
        };
        var lease = await bindings.ConfigureAsync(request, caller, default);
        http.HttpContext!.Request.Headers[AepStorageProtocol.BindingHeader] = lease.Token;
        var protectedRoutes = await hindsight.ListAsync(listing, default);
        Assert.AreEqual("bank_ensure", protectedRoutes.Tools.Single().Name);
        bindings.Revoke(caller, lease.Token);
        Assert.IsFalse((await hindsight.ListAsync(listing, default)).Tools.Any(tool => tool.Name.StartsWith("bank_", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task EnsureRecoversAfterCreationCommitsAndDeliveryFails()
    {
        using var remote = new ProviderStub { LoseFirstCreateResponse = true };
        var first = Client(remote);
        var request = Request();
        await Assert.ThrowsExactlyAsync<AscException>(() => first.EnsureAsync(request, default).AsTask());

        var restarted = Client(remote);
        var results = await Task.WhenAll(restarted.EnsureAsync(request, default).AsTask(), restarted.EnsureAsync(request, default).AsTask());

        Assert.AreEqual(1, remote.Creations);
        Assert.IsTrue(results.All(item => item.Status == AscStoreLifecycleStatus.Ready));
        Assert.AreEqual(results[0].Locator, results[1].Locator);
        Assert.AreNotEqual(first.BankId(request.OperationSelection!.Target!.InstallationUid, "/another-scope", request.OperationSelection.Target.StoreUid),
            results[0].Locator);
        Assert.AreNotEqual(first.BankId(Guid.NewGuid(), request.OperationSelection.Target.OwningScope, request.OperationSelection.Target.StoreUid),
            results[0].Locator);
    }

    [TestMethod]
    public async Task InspectionNeverCreatesAndUnsupportedVersionDoesNotSendBankRequests()
    {
        using var remote = new ProviderStub();
        var client = Client(remote);
        Assert.AreEqual(AscStoreLifecycleStatus.Missing, (await client.InspectAsync(Request(), default)).Status);
        Assert.AreEqual(0, remote.Creations);
        var before = remote.BankRequests;
        remote.Version = "0.9.0";
        await Assert.ThrowsExactlyAsync<AscException>(() => client.EnsureAsync(Request(), default).AsTask());
        Assert.AreEqual(before, remote.BankRequests);
    }

    private static HindsightBankClient Client(ProviderStub remote) =>
        new(new RecordingHttpClientFactory(remote), Options.Create(new HindsightSettings
        {
            AllowedHosts = ["hindsight.example"],
            BankIdentityKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(value => (byte)value).ToArray())
        }));

    private static AepStorageBindingRequest Request()
    {
        var empty = JsonSerializer.SerializeToElement(new { });
        var backend = HindsightContracts.Storage.Versions.Single();
        return new(HindsightContracts.StorageTypeId, backend.Version, AepStorageProtocol.Digest(backend), empty,
            [AepBoundValue.Inline("endpoint", JsonSerializer.SerializeToElement("https://hindsight.example")),
             AepBoundValue.Inline("token", JsonSerializer.SerializeToElement("fixture-token"))],
            empty, empty, empty, new string('a', 64), DateTimeOffset.UtcNow.AddSeconds(25))
        {
            OperationSelection = new(AepStorageOperationUse.StoreLifecycle, new("/instance", Guid.NewGuid(), 1, "digest"),
                AscStoreLifecycle.Ensure, HindsightContracts.Server, "bank_ensure",
                Target: new(Guid.NewGuid(), "/instance", Guid.NewGuid(), AscStoreLifecycle.ConfigurationDigest(empty), empty))
        };
    }

    private sealed class RecordingHttpClientFactory(ProviderStub provider) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(provider, disposeHandler: false);
    }

    private sealed class ProviderStub : HttpMessageHandler
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> allocations = new(StringComparer.Ordinal);
        private int bankRequests;
        public int Creations => allocations.Count;
        public int BankRequests => Volatile.Read(ref bankRequests);
        public string Version { get; set; } = HindsightContracts.SupportedApiVersion;
        public bool LoseFirstCreateResponse { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.AreEqual("fixture-token", request.Headers.Authorization?.Parameter);
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/v1/version") return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { api_version = Version }) };
            Interlocked.Increment(ref bankRequests);
            var segments = path.TrimStart('/').Split('/');
            var bankId = segments[3];
            if (request.Method == HttpMethod.Put)
            {
                Assert.AreEqual("{}", await request.Content!.ReadAsStringAsync(ct));
                if (allocations.TryAdd(bankId, 0) && LoseFirstCreateResponse) throw new HttpRequestException("Response was lost.");
            }
            return allocations.ContainsKey(bankId)
                ? new(HttpStatusCode.OK) { Content = JsonContent.Create(new { bank_id = bankId, overrides = new { } }) }
                : new(HttpStatusCode.NotFound);
        }
    }
}
