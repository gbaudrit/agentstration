using System.Net;
using System.Net.Http.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Api.Tests;

[TestClass]
public sealed class OfflineKnowledgeBootstrapTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task OfflineProfileReusesItsDependenciesAndRunsDirectAcquisitionWithoutAStore()
    {
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Agentstration:Testing:HostedServicesEnabled", "true");
            builder.UseSetting("Agentstration:Bootstrap:Path", FindCatalog());
            AwpTestWorker.Configure(builder);
        });
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Agentstration-Context", ResourceScopeRef.Instance.Value);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(ct);
        await using var scope = factory.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var identities = services.GetRequiredService<IIdentityStore>();
        if (!await identities.IsPlatformAdministratorAsync(actor.PrincipalId, ct))
            await identities.AddPlatformAdministratorAsync(new(actor.PrincipalId, services.GetRequiredService<TimeProvider>().GetUtcNow()), ct);
        var bootstrap = services.GetRequiredService<IBootstrapProfileApiService>();
        var selection = new BootstrapProfileSelection(["knowledge-memory-offline"]);
        var before = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
        Assert.IsTrue(before.CanApply, string.Join("\n", before.Resources.Select(item => item.Message)));
        var application = await bootstrap.ApplyAsync(selection, before.Digest, actor.PrincipalId, ct);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, application.Definition.Status, application.Definition.Error);
        var after = await bootstrap.PreviewAsync(selection, actor.PrincipalId, ct);
        Assert.AreEqual(before.Resources.Count, after.Resources.Count);
        Assert.IsTrue(after.Resources.All(item => item.Disposition == BootstrapResourceDisposition.Skip));

        var readiness = await client.GetFromJsonAsync<KnowledgeBindingStatus>(
            "/api/knowledge-bindings/investigations-local/readiness?scopeRef=%2Finstance", ct);
        Assert.IsNotNull(readiness);
        Assert.IsTrue(readiness.CanInstantiate);
        Assert.AreEqual(KnowledgeUnitReadiness.Direct, readiness.Units.Single(unit => unit.Key == "reference-feed").Readiness);
        Assert.AreEqual(KnowledgeUnitReadiness.Borrowed, readiness.Units.Single(unit => unit.Key == "documentation").Readiness);
        Assert.AreEqual(KnowledgeUnitReadiness.NeedsProvisioning, readiness.Units.Single(unit => unit.Key == "observations").Readiness);

        await using var worker = await AwpTestWorker.StartAsync(factory);
        const string sourceUri = "/api/datasources/investigation-reference";
        const string owner = "?scopeRef=%2Finstance";
        var source = await client.GetFromJsonAsync<DataSourceResource>(sourceUri + owner, ct);
        Assert.IsNotNull(source);
        using var started = await client.PostAsJsonAsync(sourceUri + "/acquisitions" + owner, new { }, ct);
        Assert.AreEqual(HttpStatusCode.Accepted, started.StatusCode, await started.Content.ReadAsStringAsync(ct));
        var location = started.Headers.Location;
        Assert.IsNotNull(location);
        DataSourceAcquisitionResource acquired;
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
            acquired = (await client.GetFromJsonAsync<DataSourceAcquisitionResource>(location, ct))!;
        } while (acquired.State is DataSourceAcquisitionState.Pending or DataSourceAcquisitionState.Running);

        Assert.AreEqual(DataSourceAcquisitionState.Succeeded, acquired.State, acquired.ErrorCode);
        Assert.AreEqual(source.Uid, acquired.DataSourceUid);
        Assert.AreEqual(source.Generation, acquired.DataSourceGeneration);
        Assert.AreEqual("1.0.0", acquired.Composition?.Flow.Version);
        Assert.IsNull(acquired.Dataset);
        Assert.IsNull(acquired.Content);
    }

    private static string FindCatalog()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var catalog = Path.Combine(directory.FullName, "deploy", "bootstrap", "profiles");
            if (Directory.Exists(catalog)) return catalog;
        }
        throw new DirectoryNotFoundException("The repository Bootstrap catalog is unavailable.");
    }
}
