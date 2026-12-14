using System.Net;
using System.Net.Http.Json;
using System.Text;
using Agentstration.Api.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Storage.Sqlite;
using Agentstration.Resources;
using Agentstration.Secrets;
using Agentstration.Security.Contracts;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Api.Models;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

using static Agentstration.TestFixtures.SourceRegistryBehaviorFixtures;

namespace Agentstration.Management.Tests;

[TestClass]
public sealed class SourceRegistryManagementTests
{
    [TestMethod]
    public async Task OfficialApiIsSeededOfflineAndMutationsRequirePlatformAdministrator()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));
        using var client = factory.CreateClient();

        var forbidden = await client.GetAsync("/api/sourceregistries");
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.GetAsync("/api/sourceregistries/discovery")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Forbidden,
            (await client.GetAsync($"/api/sourceregistries/{SourceRegistryWellKnown.OfficialName}/trust")).StatusCode);
        var context = await client.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
        Assert.IsNotNull(context);
        await factory.Services.GetRequiredService<IIdentityStore>().AddPlatformAdministratorAsync(
            new PlatformAdministrator(context.Context.PrincipalId, DateTimeOffset.UtcNow),
            default);
        client.DefaultRequestHeaders.Add(
            RequestContextMiddleware.ConsoleContextHeader,
            ResourceScopeRef.Instance.Value);

        using var listResponse = await client.GetAsync("/api/sourceregistries");
        Assert.AreEqual(HttpStatusCode.OK, listResponse.StatusCode, await listResponse.Content.ReadAsStringAsync());
        var list = await listResponse.Content.ReadFromJsonAsync<ValueResponse<SourceRegistryRegistrationView>>();
        var official = list!.Value.Single();
        Assert.AreEqual(SourceRegistryWellKnown.OfficialIndexUrl, official.Registration.Definition.IndexUrl.AbsoluteUri);
        Assert.AreEqual(SourceRegistryObservedStatus.NeverFetched, official.Observed.Definition.Status);
        var discovery = await client.GetFromJsonAsync<SourceRegistryDiscoveryPage>("/api/sourceregistries/discovery");
        Assert.IsNotNull(discovery);
        Assert.AreEqual(0, discovery.Total);
        var originTrust = await client.GetFromJsonAsync<SourceRegistryOriginTrustView>(
            $"/api/sourceregistries/{SourceRegistryWellKnown.OfficialName}/trust");
        Assert.IsNotNull(originTrust);
        Assert.AreEqual(SourceRegistryOriginClassification.Official, originTrust.Classification);
        var sourceTrust = await client.GetFromJsonAsync<SourceRegistrySourceTrustView>(
            "/api/sourceregistries/trust/sources/agentstration/sample/versions/1");
        Assert.IsNotNull(sourceTrust);
        Assert.AreEqual(SourceRegistryVerificationStatus.Unverified, sourceTrust.VersionStatus);

        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/sourceregistries/{SourceRegistryWellKnown.OfficialName}")
        {
            Content = JsonContent.Create(new PutSourceRegistryRequest(
                official.Registration.Definition with
                {
                    IndexUrl = new Uri("https://registry.example/v1/index.json"),
                    Enabled = false
                }))
        };
        update.Headers.TryAddWithoutValidation("If-Match", official.Registration.ETag);
        using var response = await client.SendAsync(update);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        var changed = await response.Content.ReadFromJsonAsync<SourceRegistryRegistrationView>();
        Assert.IsNotNull(changed);
        Assert.IsFalse(changed.Registration.Definition.Enabled);
        Assert.AreEqual(SourceRegistryObservedStatus.Disabled, changed.Observed.Definition.Status);

        using var create = await client.PostAsJsonAsync("/api/sourceregistries", new CreateSourceRegistryRequest(
            "community",
            new SourceRegistryRegistrationProperties
            {
                DisplayName = "Community registry",
                IndexUrl = new Uri("https://registry.community.example/v1/index.json"),
                TrustPolicy = SourceRegistryTrustPolicy.Untrusted
            }));
        Assert.AreEqual(HttpStatusCode.Created, create.StatusCode, await create.Content.ReadAsStringAsync());
        var community = await create.Content.ReadFromJsonAsync<SourceRegistryRegistrationView>();
        Assert.IsNotNull(community);

        using var put = new HttpRequestMessage(HttpMethod.Put, "/api/sourceregistries/community")
        {
            Content = JsonContent.Create(new PutSourceRegistryRequest(
                community.Registration.Definition with { DisplayName = "Community registry updated", Enabled = false }))
        };
        put.Headers.TryAddWithoutValidation("If-Match", community.Registration.ETag);
        using var putResponse = await client.SendAsync(put);
        Assert.AreEqual(HttpStatusCode.OK, putResponse.StatusCode, await putResponse.Content.ReadAsStringAsync());
        var updatedCommunity = await putResponse.Content.ReadFromJsonAsync<SourceRegistryRegistrationView>();
        Assert.IsNotNull(updatedCommunity);

        using var stale = new HttpRequestMessage(HttpMethod.Put, "/api/sourceregistries/community")
        {
            Content = JsonContent.Create(new PutSourceRegistryRequest(community.Registration.Definition))
        };
        stale.Headers.TryAddWithoutValidation("If-Match", community.Registration.ETag);
        using var staleResponse = await client.SendAsync(stale);
        Assert.AreEqual(HttpStatusCode.Conflict, staleResponse.StatusCode);

        using var delete = new HttpRequestMessage(HttpMethod.Delete, "/api/sourceregistries/community");
        delete.Headers.TryAddWithoutValidation("If-Match", updatedCommunity.Registration.ETag);
        using var deleteResponse = await client.SendAsync(delete);
        Assert.AreEqual(HttpStatusCode.NoContent, deleteResponse.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("/api/sourceregistries/community")).StatusCode);

        var audits = await factory.Services.GetRequiredService<ISecurityAuditStore>().ListLatestAsync(20, default);
        Assert.IsTrue(audits.Any(value => value.Action == SecurityAuditActions.SourceRegistryConfigurationUpdated
            && value.ActorPrincipalId == context.Context.PrincipalId));
        Assert.IsTrue(audits.Any(value => value.Action == SecurityAuditActions.SourceRegistryCreated));
        Assert.IsTrue(audits.Any(value => value.Action == SecurityAuditActions.SourceRegistryDeleted));
    }

    [TestMethod]
    public async Task ScheduledBackoffSurvivesProcessRestart()
    {
        var database = Path.Combine(Path.GetTempPath(), $"agentstration-registry-schedule-{Guid.NewGuid():N}.db");
        var clock = new MutableTimeProvider(DateTimeOffset.Parse(
            "2026-09-10T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            await using (var first = await DurableFixture.CreateAsync(database, clock))
            {
                using var system = first.Context.PushSystem();
                _ = await first.Service.CreateAsync(
                    "restart",
                    Registration("https://registry.example/v1/index.json") with
                    {
                        RefreshPolicy = new SourceRegistryRefreshPolicy
                        {
                            PeriodicEnabled = true,
                            Interval = TimeSpan.FromMinutes(10),
                            InitialBackoff = TimeSpan.FromSeconds(30),
                            MaximumBackoff = TimeSpan.FromMinutes(2),
                            Jitter = TimeSpan.Zero
                        }
                    },
                    default);
                first.Documents.Failure = new SourceRetrievalException("source_registry_unavailable", "Unavailable.");
                await first.Scheduler.RunDueRegistriesAsync(default);
                var failed = await first.Service.GetAsync("restart", default);
                Assert.AreEqual(1, failed!.Observed.Definition.ConsecutiveFailures);
            }

            clock.Advance(TimeSpan.FromSeconds(29));
            await using (var restarted = await DurableFixture.CreateAsync(database, clock))
            {
                using var system = restarted.Context.PushSystem();
                restarted.Documents.Failure = new SourceRetrievalException("source_registry_unavailable", "Unavailable.");
                await restarted.Scheduler.RunDueRegistriesAsync(default);
                Assert.IsEmpty(restarted.Documents.Requests);

                clock.Advance(TimeSpan.FromSeconds(1));
                await restarted.Scheduler.RunDueRegistriesAsync(default);
                Assert.HasCount(1, restarted.Documents.Requests);
                var failed = await restarted.Service.GetAsync("restart", default);
                Assert.AreEqual(2, failed!.Observed.Definition.ConsecutiveFailures);
                var history = await restarted.Service.ListRefreshesAsync("restart", 10, default);
                CollectionAssert.AreEqual(new[] { 1, 0 }, history.Select(value => value.Definition.RetryCount).ToArray());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(database)) File.Delete(database);
        }
    }

    private sealed class DurableFixture : IAsyncDisposable
    {
        private readonly ServiceProvider services;

        private DurableFixture(ServiceProvider services, CurrentRequestContext context, SourceRegistryManagementService service,
            SourceRefreshScheduler scheduler, FakeDocuments documents)
        {
            this.services = services;
            Context = context;
            Service = service;
            Scheduler = scheduler;
            Documents = documents;
        }

        public SourceRegistryManagementService Service { get; }
        public SourceRefreshScheduler Scheduler { get; }
        public FakeDocuments Documents { get; }
        public CurrentRequestContext Context { get; }

        public static async Task<DurableFixture> CreateAsync(string database, TimeProvider timeProvider)
        {
            var services = new ServiceCollection()
                .AddSingleton(timeProvider)
                .AddSingleton<CurrentRequestContext>()
                .AddSingleton<ICurrentRequestContext>(provider => provider.GetRequiredService<CurrentRequestContext>())
                .AddSingleton<IRequestContextScopeFactory>(provider => provider.GetRequiredService<CurrentRequestContext>())
                .AddSqliteControlPlane($"Data Source={database}")
                .BuildServiceProvider();
            var context = services.GetRequiredService<CurrentRequestContext>();
            using (context.PushSystem())
                await services.GetRequiredService<IResourceStore>().InitializeAsync(default);
            var documents = new FakeDocuments();
            var service = new SourceRegistryManagementService(
                services.GetRequiredService<IResourceStore>(),
                new SourceRegistryIndexReader(),
                new SourceRegistryReader(),
                new SourceRegistryRuntimeReferenceResolver(),
                documents,
                new MemoryCache(),
                new FakeVersion(),
                new ResourceScopeOperationService(context, context, null!, null!, null!,
                    services.GetRequiredService<IResourceScopeResolver>()),
                context,
                context,
                new FakeAudit(),
                timeProvider,
                NullLogger<SourceRegistryManagementService>.Instance);
            return new DurableFixture(services, context, service,
                new SourceRefreshScheduler(null!, null!, context, timeProvider, service), documents);
        }

        public async ValueTask DisposeAsync()
        {
            await services.DisposeAsync();
        }
    }
}
