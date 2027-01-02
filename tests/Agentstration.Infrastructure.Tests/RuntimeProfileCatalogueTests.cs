using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Runtime.Abstractions;
using Agentstration.Runtime.Profiles;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class RuntimeProfileCatalogueTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task SQLiteRuntimeProfileCatalogueExcludesUnlistedAndPreservesExactRead()
    {
        var directory = Directory.CreateTempSubdirectory("runtime-profile-catalogue-");
        var token = TestContext.CancellationToken;
        try
        {
            var connection = $"Data Source={Path.Combine(directory.FullName, "catalogue.db")};Pooling=False";
            await using var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, TimeProvider.System);
            var resources = host.GetRequiredService<IResourceStore>();
            await resources.InitializeAsync(token);
            var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
            var context = host.GetRequiredService<CurrentRequestContext>();
            var service = new RuntimeProfileManagementService(resources, null!, context, null!, lifecycle);
            var owner = ResourceScopeRef.Instance;
            var ns = ResourceNamespace.Parse("profile-catalogue");
            var kind = RuntimeProfileResourceKinds.RuntimeProfile;
            StoredResource<RuntimeProfileResource> retired;
            using (context.PushSystem())
            {
                retired = await SaveAsync("a-retired");
                var retained = await SaveAsync("b-deprecated");
                await SaveAsync("c-listed");
                await SetListingAsync(retired.Value, listed: false, deprecated: false);
                await SetListingAsync(retained.Value, listed: true, deprecated: true);
            }

            using var ordinary = context.PushInstance(new RequestContext(Guid.NewGuid(), Guid.Empty, Guid.Empty));
            var listed = await service.ListAsync(token);
            CollectionAssert.AreEqual(new[] { "b-deprecated", "c-listed" }, listed.Select(item => item.Value.Name).ToArray());
            var unchanged = await service.GetExactAsync(owner, ns, retired.Value.Name, token);
            Assert.AreEqual(retired.Value.Uid, unchanged!.Value.Uid);
            Assert.AreEqual(retired.ETag, unchanged.ETag);
            Assert.AreEqual(retired.Value.Generation, unchanged.Value.Generation);
            Assert.AreEqual(retired.Value.Definition.RuntimeType, unchanged.Value.Definition.RuntimeType);

            Task<StoredResource<RuntimeProfileResource>> SaveAsync(string name) => resources.PutExactAsync(owner, new RuntimeProfileResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = kind,
                ScopeRef = owner,
                Generation = 1,
                Metadata = new() { Name = name, Namespace = ns },
                Definition = new() { DisplayName = name, RuntimeType = "local" }
            }, null, true, token);

            Task SetListingAsync(RuntimeProfileResource profile, bool listed, bool deprecated) => lifecycle.PutAsync(
                new(new(profile.Uid, new(owner, ns, kind, profile.Name)), IsListed: listed, IsDeprecated: deprecated), null, token);
        }
        finally { directory.Delete(recursive: true); }
    }
}
