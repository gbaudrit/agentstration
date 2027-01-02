using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Asc.Abstractions;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Extensions.Aep;
using Agentstration.Extensions.Contracts;
using Agentstration.Extensions.Hindsight;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.ConnectedServices;
using Agentstration.Infrastructure.Storage;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Secrets.Abstractions;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace Agentstration.Management.Tests;

public sealed partial class StorageApiTests
{
    // Disposable, loopback-only test identity.
    private const string HindsightFixtureToken = "public-disposable-hindsight-store-fixture";

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task HindsightStoreReusesItsPersistedBankLocatorAfterCoreRestart(bool restoreBackup, bool loseCreateReply)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var ct = limit.Token;
        var root = Directory.CreateTempSubdirectory("hindsight-store-restart-");
        try
        {
            var provider = new HindsightProvider { LoseCreateReply = loseCreateReply };
            var clock = new RetirementClock();
            ManualStoreBindingRequest request;
            var selections = new ConcurrentQueue<AepStorageOperationSelection>();
            HttpMessageInvoker? secretAuthority = null;
            await using var extension = HindsightExtension(provider, selections, (request, token) => secretAuthority!.SendAsync(request, token));
            await extension.StartAsync(ct);
            var endpoint = new Uri(extension.Urls.Single());

            var scope = ResourceScopeRef.Instance;
            var dataDirectory = root.CreateSubdirectory("original");
            StoreResource original;
            await using (var first = Factory().WithWebHostBuilder(ConfigureCore))
            {
                using var client = first.CreateClient();
                using var transport = new HttpMessageInvoker(first.Server.CreateHandler());
                secretAuthority = transport;
                SelectConsoleContext(client, scope);
                var actor = await GetBootstrapContextAsync(first);
                using var caller = first.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
                var profile = await CreateHindsightProfileAsync(first.Services, endpoint, scope, ct);
                request = new(Guid.NewGuid(), "Hindsight notes", Profile: profile, ScopeRef: scope);
                using var created = await client.PostAsJsonAsync("/api/stores/bindings", request, ct);
                await Status(created, loseCreateReply ? HttpStatusCode.Accepted : HttpStatusCode.OK);
                original = (await created.Content.ReadFromJsonAsync<StoreResource>(ct))!;
                Assert.AreEqual(loseCreateReply ? ProvisioningState.Accepted : ProvisioningState.Succeeded, original.Status.ProvisioningState);
                if (loseCreateReply) Assert.AreEqual("outcome-uncertain", original.Provisioning!.Observation);
            }

            if (restoreBackup)
            {
                var restored = root.CreateSubdirectory("restored");
                foreach (var file in dataDirectory.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    var path = System.IO.Path.Combine(restored.FullName, System.IO.Path.GetRelativePath(dataDirectory.FullName, file.FullName));
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                    file.CopyTo(path);
                }
                dataDirectory = restored;
            }

            var bank = provider.Creations.Single();
            var initial = selections.Single(selection => selection.Operation == AscStoreLifecycle.Ensure);
            Assert.AreEqual(original.Uid, initial.Target!.StoreUid);
            Assert.IsNull(initial.Target.Locator);
            var beforeInspection = selections.Count;
            var readsBeforeInspection = provider.Inspections.Count;
            // Advance only the binding retry policy. AEP leases continue to use the real clock.
            clock.Advance(TimeSpan.FromSeconds(3));
            await using var restarted = Factory().WithWebHostBuilder(ConfigureCore);
            using var resumed = restarted.CreateClient();
            using var resumedTransport = new HttpMessageInvoker(restarted.Server.CreateHandler());
            secretAuthority = resumedTransport;
            SelectConsoleContext(resumed, scope);
            if (loseCreateReply)
            {
                var retries = await Task.WhenAll(resumed.PostAsJsonAsync("/api/stores/bindings", request, ct),
                    resumed.PostAsJsonAsync("/api/stores/bindings", request, ct));
                Assert.IsTrue(retries.Any(reply => reply.StatusCode == HttpStatusCode.OK));
                foreach (var reply in retries)
                {
                    using (reply)
                    {
                        Assert.IsTrue(reply.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted);
                        var current = (await reply.Content.ReadFromJsonAsync<StoreResource>(ct))!;
                        Assert.AreEqual(original.Uid, current.Uid);
                        Assert.AreEqual(original.Provisioning!.ResolutionKey, current.Provisioning!.ResolutionKey);
                        Assert.AreEqual(original.Provisioning.ExpectedConfigurationDigest, current.Provisioning.ExpectedConfigurationDigest);
                        Assert.AreEqual(original.Definition.ProfileVersion, current.Definition.ProfileVersion);
                    }
                }
                var retry = selections.Where(selection => selection.Operation == AscStoreLifecycle.Ensure).Skip(1).Single();
                Assert.AreEqual(initial.Storage, retry.Storage);
                Assert.AreEqual(initial.Target.ConfigurationDigest, retry.Target!.ConfigurationDigest);
                Assert.AreEqual(initial.Target.StoreUid, retry.Target.StoreUid);
                beforeInspection = selections.Count;
                readsBeforeInspection = provider.Inspections.Count;
            }
            using var observation = await resumed.PostAsync($"/api/stores/{original.Name}/provisioning?scopeRef=%2Finstance", null, ct);
            await Status(observation, HttpStatusCode.OK);
            var observed = (await observation.Content.ReadFromJsonAsync<StoreResource>(ct))!;
            Assert.AreEqual(ProvisioningState.Succeeded, observed.Status.ProvisioningState);
            Assert.AreEqual(original.Uid, observed.Uid);
            Assert.AreEqual(original.Definition.ProfileVersion, observed.Definition.ProfileVersion);

            var inspection = selections.Skip(beforeInspection).Single();
            Assert.AreEqual(AscStoreLifecycle.Inspect, inspection.Operation);
            Assert.AreEqual(initial.Storage, inspection.Storage);
            Assert.IsNotNull(inspection.Target);
            Assert.AreEqual(initial.Target.InstallationUid, inspection.Target.InstallationUid);
            Assert.AreEqual(initial.Target.OwningScope, inspection.Target.OwningScope);
            Assert.AreEqual(original.Uid, inspection.Target.StoreUid);
            Assert.AreEqual(bank, inspection.Target.Locator);
            Assert.AreEqual(bank, provider.Inspections.Skip(readsBeforeInspection).Single());
            Assert.HasCount(1, provider.Creations, "Restarting the Core must not create another Hindsight bank.");

            void ConfigureCore(IWebHostBuilder core)
            {
                ConfigurePersistentCore(core.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost"),
                    dataDirectory.FullName);
                if (loseCreateReply)
                    core.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton(provider =>
                        ActivatorUtilities.CreateInstance<StoreBindingService>(provider, clock))));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static WebApplication HindsightExtension(HindsightProvider provider, ConcurrentQueue<AepStorageOperationSelection> selections,
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> secretAuthority)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Aep:EnrollmentMode"] = "Disabled",
            ["Hindsight:AllowedClients:0"] = "store-fixture",
            ["Hindsight:AllowedHosts:0"] = "127.0.0.1",
            ["Hindsight:AllowLoopbackWithoutTls"] = "true",
            ["Hindsight:ReflectEnabled"] = "false",
            ["Hindsight:RetainEnabled"] = provider.EnableWrites ? "true" : "false",
            ["Hindsight:BankIdentityKey"] = Convert.ToBase64String(new byte[32])
        });
        builder.Services.AddAepStaticBearerAuthentication(options => options.AddToken("fixture", "store-fixture", HindsightFixtureToken));
        builder.Services.PostConfigure<HttpClientFactoryOptions>("hindsight", options => options.HttpMessageHandlerBuilderActions.Add(
            handler => handler.PrimaryHandler = new FixtureForwarder(provider.SendAsync)));
        builder.Services.PostConfigure<HttpClientFactoryOptions>("hindsight-secret", options => options.HttpMessageHandlerBuilderActions.Add(
            handler => handler.PrimaryHandler = new FixtureForwarder((request, token) => secretAuthority(request, token))));
        builder.Services.AddSingleton<IStartupFilter>(new HindsightBindingObserver(selections));
        return HindsightProgram.BuildApplication(builder);
    }

    private static async Task<StoreProfileVersionReference> CreateHindsightProfileAsync(IServiceProvider services,
        Uri endpoint, ResourceScopeRef scope, CancellationToken ct, bool includeTools = false, string storeType = HindsightContracts.RecallStoreTypeId)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", HindsightFixtureToken);
        var manifest = (await http.GetFromJsonAsync<AepManifest>(new Uri(endpoint, AepProtocol.DiscoveryPath), AepProtocol.JsonOptions, ct))!;
        var secrets = services.GetRequiredService<SecretManagementService>();
        const string name = "hindsight-fixture";
        await secrets.CreateVaultAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Vault,
            ScopeRef = scope,
            Metadata = new() { Name = name },
            Definition = new() { DisplayName = "Hindsight fixture", ProviderType = "local" }
        }, ct);
        await secrets.CreateSecretAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = SecretResourceKinds.Secret,
            ScopeRef = scope,
            Metadata = new() { Name = name },
            Definition = new() { DisplayName = "Hindsight fixture", Vault = new(name, scope), Key = "token" }
        }, ct);
        using var secret = new SecretValue(Encoding.UTF8.GetBytes(HindsightFixtureToken));
        await secrets.SetValueExactAsync(scope, name, secret, ct);

        var registration = (await services.GetRequiredService<IResourceStore>().PutExactAsync(scope, new ExtensionRegistrationResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ExtensionKinds.ExtensionRegistration,
            ScopeRef = scope,
            Metadata = new() { Name = name },
            Generation = 1,
            Definition = new()
            {
                DisplayName = "Hindsight fixture",
                Endpoint = endpoint,
                ExpectedExtensionId = manifest.Extension.Id,
                AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
                Credential = new(name, scope)
            }
        }, null, true, ct)).Value;
        var historical = manifest with
        {
            Capabilities = manifest.Capabilities.Where(capability => capability.Key is not
            (AepDeclarativeCatalogueProtocol.StorageTypesCapability or AepDeclarativeCatalogueProtocol.ConnectedServiceTypesCapability)).ToDictionary()
        };
        await ActivatorUtilities.CreateInstance<AepStorageTypeProvisioner>(services).ProvisionAsync(registration, historical, ct);
        await ActivatorUtilities.CreateInstance<AepEnrollmentConnectedServiceTypeProvisioner>(services).ProvisionAsync(registration, historical, ct);
        if (includeTools)
            await ActivatorUtilities.CreateInstance<Agentstration.Infrastructure.Tools.AepEnrollmentToolProvisioner>(services)
                .ProvisionAsync(registration, historical, ct);

        var ns = ResourceNamespace.Parse(manifest.Extension.Id);
        var serviceType = (await services.GetRequiredService<ConnectedServiceTypeManagementService>()
            .GetExactAsync(scope, ns, HindsightContracts.Service.Id, ct))!.Value;
        var serviceVersion = serviceType.Definition.Versions.Single();
        var service = (await services.GetRequiredService<ConnectedServiceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = ConnectedServiceResourceKinds.ConnectedService,
            ScopeRef = scope,
            Metadata = new() { Name = name },
            Definition = new()
            {
                DisplayName = "Hindsight fixture",
                Options = Empty,
                Type = new() { Type = new(serviceType.Name, scope, ns), TypeUid = serviceType.Uid, Version = serviceVersion.Version, SchemaDigest = serviceVersion.SchemaDigest },
                Bindings =
                [
                    new() { InputId = "endpoint", Kind = ConnectedServiceBindingKind.Literal, Literal = JsonSerializer.SerializeToElement("http://127.0.0.1:1/") },
                    new() { InputId = "token", Kind = ConnectedServiceBindingKind.Secret, Secret = new(new(ResourceNamespace.Default, SecretResourceKinds.Secret, name), scope) }
                ]
            }
        }, ct)).Value;
        var type = (await services.GetRequiredService<StorageTypeManagementService>().GetExactAsync(scope, ns, HindsightContracts.StorageTypeId, ct))!.Value;
        var storageVersion = type.Definition.Versions.Single();
        var storage = (await services.GetRequiredService<StorageManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            ScopeRef = scope,
            Metadata = new() { Name = name },
            Definition = new()
            {
                DisplayName = "Hindsight fixture",
                Type = new() { Type = new(type.Name, scope, ns), TypeUid = type.Uid, Version = storageVersion.Version, SchemaDigest = storageVersion.SchemaDigest, ContractDigest = storageVersion.ContractDigest },
                ConnectedService = new() { Service = new(service.Address, scope), ServiceUid = service.Uid, Generation = service.Generation },
                ConnectedServiceType = service.Definition.Type,
                Bindings = storageVersion.Requirements.Select(requirement => new StorageExportBinding(requirement.Id,
                    serviceVersion.Exports.Single(export => export.Id == requirement.Id))).ToArray(),
                Configuration = Empty,
                Envelope = Empty
            }
        }, ct)).Value;
        var storageReference = new StorageRevisionReference(new(scope, storage.Namespace, storage.Kind, storage.Name),
            storage.Uid, storage.Generation, StorageDigests.Binding(storage.Definition));
        var profiles = services.GetRequiredService<StoreProfileManagementService>();
        var choice = (await profiles.ListStoreTypesAsync(storageReference, scope, null, ct))
            .Single(option => option.Type.ContributionId == storeType);
        var properties = new StoreProfileProperties("Hindsight fixture", storageReference, choice.Type, Empty, choice.Operations);
        var draft = await profiles.CreateAsync(new(name, properties, scope), ct);
        return StoreProfileManagementService.Reference((await profiles.PublishAsync(scope, draft.Value.Namespace, name, "1.0.0", draft.ETag, ct)).Value);
    }

    private sealed class HindsightBindingObserver(ConcurrentQueue<AepStorageOperationSelection> selections) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => application =>
        {
            application.Use(async (HttpContext context, RequestDelegate downstream) =>
            {
                var request = context.Request;
                if (HttpMethods.IsPost(request.Method) && request.Path == AepStorageProtocol.BindingPath)
                {
                    request.EnableBuffering();
                    var binding = await request.ReadFromJsonAsync<AepStorageBindingRequest>(AepProtocol.JsonOptions, context.RequestAborted);
                    request.Body.Position = 0;
                    if (binding?.OperationSelection is { } selection) selections.Enqueue(selection);
                }
                await downstream(context);
            });
            next(application);
        };
    }

    private sealed class FixtureForwarder(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }

    private sealed class HindsightProvider
    {
        public bool LoseCreateReply { get; init; }
        public bool EnableWrites { get; init; }
        public ConcurrentDictionary<string, string> Notes { get; } = new();
        public ConcurrentQueue<string> Creations { get; } = new();
        public ConcurrentQueue<string> Inspections { get; } = new();
        public ConcurrentQueue<(string Bank, string? Query)> Recalls { get; } = new();

        public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.AreEqual(HindsightFixtureToken, request.Headers.Authorization?.Parameter);
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/v1/version")
                return Reply(new { api_version = HindsightContracts.SupportedApiVersion });
            var parts = path.Split('/');
            Assert.IsTrue(path.StartsWith("/v1/default/banks/", StringComparison.Ordinal), path);
            var id = parts[4];
            if (request.Method == HttpMethod.Put && parts.Length == 5)
            {
                Assert.AreEqual("{}", await request.Content!.ReadAsStringAsync(ct));
                Creations.Enqueue(id);
                if (LoseCreateReply) throw new HttpRequestException("Committed bank creation lost its reply.");
                return Reply(new { bank_id = id });
            }
            if (EnableWrites && request.Method == HttpMethod.Post && parts is [_, _, _, _, _, "memories"])
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                var operation = body.GetProperty("operation_id").GetGuid();
                var item = body.GetProperty("items").EnumerateArray().Single();
                Assert.AreEqual(operation, item.GetProperty("document_id").GetGuid());
                Assert.IsTrue(Notes.TryAdd(id, item.GetProperty("content").GetString()!));
                return Reply(new { success = true, bank_id = id, operation_id = operation });
            }
            if (EnableWrites && request.Method == HttpMethod.Get && parts is [_, _, _, _, _, "operations", _])
                return Reply(new { status = "completed" });
            if (request.Method == HttpMethod.Post && parts is [_, _, _, _, _, "memories", "recall"])
            {
                var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                Recalls.Enqueue((id, body.GetProperty("query").GetString()));
                if (EnableWrites) return Reply(new { results = new[] { new { text = Notes[id] } } });
                var memory = Array.IndexOf(Creations.ToArray(), id) + 1;
                return Reply(new { results = new[] { new { text = $"memory {memory}" } } });
            }
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("config", parts[5]);
            Inspections.Enqueue(id);
            return Creations.Contains(id) ? Reply(new { bank_id = id, overrides = new { } })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Reply<T>(T body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
