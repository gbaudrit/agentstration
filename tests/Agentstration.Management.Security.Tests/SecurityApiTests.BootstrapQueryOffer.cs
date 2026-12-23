using System.Net;
using System.Net.Http.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Stores;
using Agentstration.Work.Contracts;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class SecurityApiTests
{
    [TestMethod]
    public async Task BootstrapRejectsMissingNamedQueryToolBeforeAllocation()
    {
        var directory = Directory.CreateTempSubdirectory("review1614-");
        try
        {
            const string profile = "knowledge-memory-offline";
            var source = Path.Combine(FindQueryOfferBootstrapCatalog(), profile);
            var target = Directory.CreateDirectory(Path.Combine(directory.FullName, profile));
            foreach (var file in Directory.EnumerateFiles(source, "*.yaml"))
            {
                var name = Path.GetFileName(file);
                var content = File.ReadAllText(file).ReplaceLineEndings("\n");
                if (name is "30-knowledge.yaml" or "40-knowledge-binding.yaml")
                {
                    Assert.IsTrue(content.Contains("operation: acquire", StringComparison.Ordinal));
                    content = content.Replace("operation: acquire", "operation: query", StringComparison.Ordinal);
                    if (name == "40-knowledge-binding.yaml")
                        content = content.Replace("  toolOffers:", "  toolOffers:\n    - unit: reference-feed\n      operation: { operation: query }", StringComparison.Ordinal);
                }
                if (name == "40-knowledge-binding.yaml")
                {
                    Assert.IsTrue(content.Contains("      dataSource:", StringComparison.Ordinal));
                    content = content.Replace("      dataSource:",
                        "      publishedQueryTool: { name: missing-feed, namespace: default, scopeRef: /instance }\n      dataSource:",
                        StringComparison.Ordinal);
                }
                File.WriteAllText(Path.Combine(target.FullName, name), content);
            }
            await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("Agentstration:Bootstrap:Path", directory.FullName);
            });
            using var client = factory.CreateClient();
            var actor = await factory.Services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            await using var scope = factory.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var identities = services.GetRequiredService<IIdentityStore>();
            if (!await identities.IsPlatformAdministratorAsync(actor.PrincipalId, default))
                await identities.AddPlatformAdministratorAsync(new(actor.PrincipalId, services.GetRequiredService<TimeProvider>().GetUtcNow()), default);
            var bootstrap = services.GetRequiredService<IBootstrapProfileApiService>();
            var selection = new BootstrapProfileSelection([profile]);
            var before = await bootstrap.PreviewAsync(selection, actor.PrincipalId, default);
            Assert.IsFalse(before.CanApply);
            Assert.AreEqual(BootstrapResourceDisposition.Invalid, before.Resources.Single(item => item.Kind == "KnowledgeBinding").Disposition);
            using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(actor);
            var stores = await factory.Services.GetRequiredService<IResourceStore>().ListExactAsync<StoreResource>(
                ResourceScopeRef.Instance, StoreResourceKinds.Store, 0, 100, default);
            Assert.IsFalse(stores.Any(item => item.Value.Name == "common-documentation"));
        }
        finally { directory.Delete(recursive: true); }
    }


    private static string FindQueryOfferBootstrapCatalog()
    {
        foreach (var root in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            {
                var catalog = Path.Combine(directory.FullName, "deploy", "bootstrap", "profiles");
                if (Directory.Exists(Path.Combine(catalog, "knowledge-memory-offline"))) return catalog;
            }
        }
        throw new DirectoryNotFoundException("The repository Bootstrap catalog is unavailable.");
    }
}
