using System.Text.Json;
using Agentstration.ConnectedServices;
using Agentstration.ConnectedServices.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage;
using Agentstration.Storage.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using static Agentstration.Management.Tests.BootstrapConnectedServiceBindingFixture;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    [TestMethod]
    public async Task GuidStartupReferenceBindsTheEarlierConnectionAndPreservesItOnReplay()
    {
        using var directory = new TemporaryDirectory();
        await WriteConnectionBindingProfilesAsync(directory.Path, "instance", includeCollectionSchema: true);
        var guid = Guid.NewGuid().ToString("D");
        var settings = Path.Combine(directory.Path, guid + ".appsettings.json");
        await File.WriteAllTextAsync(settings, JsonSerializer.Serialize(new Dictionary<string, object>
        {
            [guid] = new
            {
                Bootstrap = new
                {
                    InitialBootstrapEnabled = true,
                    ProfileReferences = new object[]
            {
                new { Path = Path.Combine(directory.Path, "binding-infrastructure") },
                new { Path = Path.Combine(directory.Path, "binding-consumer"), Bindings = new[]
                { new { Profile = "binding-consumer", Name = "database", Target = "binding-http", ScopeRef = "/instance" } } }
            }
                }
            }
        }));
        await using var factory = BindingFactory(directory.Path)
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "true");
                builder.UseSetting("Agentstration:Bootstrap:EnableAdditionalSettingsBootstrap", "true");
                builder.UseSetting("Agentstration:AdditionalSettings:0", settings);
            });
        using var client = factory.CreateClient();
        var state = factory.Services.GetRequiredService<BootstrapStartupState>();
        Assert.IsTrue(state.IsReady);
        await using var scope = factory.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IResourceStore>();
        Guid storageId;
        using (scope.ServiceProvider.GetRequiredService<IRequestContextScopeFactory>().PushSystem())
        {
            storageId = (await store.GetExactAsync<StorageResource>(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "binding-content"), default))!.Value.Uid;
            await scope.ServiceProvider.GetRequiredService<BootstrapStartupCoordinator>().ExecuteAsync(_ => Task.CompletedTask, default);
            Assert.AreEqual(storageId, (await store.GetExactAsync<StorageResource>(new(ResourceScopeRef.Instance, ResourceNamespace.Default, "Storage", "binding-content"), default))!.Value.Uid);
        }
    }

}
