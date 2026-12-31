using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class StoreCatalogueListTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private static readonly ResourceNamespace Namespace = ResourceNamespace.Default;

    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    [DataRow(StoreResourceKinds.Store)]
    [DataRow(StoreProfileKinds.Definition)]
    public async Task SQLitePagesOverListedEntriesAndPreservesExactReads(string kind)
    {
        var directory = Directory.CreateTempSubdirectory("store-catalogue-");
        var token = TestContext.CancellationToken;
        try
        {
            var connection = $"Data Source={Path.Combine(directory.FullName, "catalogue.db")};Pooling=False";
            await using var host = BootstrapDeclarativeRecoveryTests.CreateHost(connection, postgres: false, TimeProvider.System);
            var resources = host.GetRequiredService<IResourceStore>();
            await resources.InitializeAsync(token);
            var lifecycle = host.GetRequiredService<IResourceLifecycleStore>();
            var context = host.GetRequiredService<CurrentRequestContext>();
            var scopes = new ResourceScopeOperationService(context, context, null!, null!, host.GetRequiredService<IIdentityStore>(),
                host.GetRequiredService<IResourceScopeResolver>());
            var digest = "sha256:" + new string('a', 64);
            var backend = new StorageRevisionReference(new(Owner, Namespace, StorageResourceKinds.Storage, "catalogue-fixture"),
                Guid.Parse("da72353e-d234-46c3-8da8-6493cd2dfd2b"), 1, digest);
            var hidden = new HashSet<int> { 0, 2, 198, 200, 203 };

            if (kind == StoreResourceKinds.Store)
            {
                var stores = new StoreService(resources, scopes, null!, null!, null!, null!, [], TimeProvider.System, lifecycle: lifecycle);
                await VerifyAsync(stores.ListAsync, stores.GetAsync, name => new StoreResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = kind,
                    ScopeRef = Owner,
                    Generation = 1,
                    Metadata = new() { Name = name, Namespace = Namespace },
                    Definition = new(name, backend)
                });
            }
            else
            {
                var profiles = new StoreProfileManagementService(resources, scopes, null!, null!, null!, null!, TimeProvider.System, lifecycle);
                await VerifyAsync(profiles.ListAsync, profiles.GetAsync, name => new StoreProfileDefinitionResource
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = kind,
                    ScopeRef = Owner,
                    Generation = 1,
                    Metadata = new() { Name = name, Namespace = Namespace },
                    Definition = new(name, backend, new("fixture", "1.0.0", digest), JsonSerializer.SerializeToElement(new { }), [])
                });
            }

            async Task VerifyAsync<T>(Func<int, int, CancellationToken, Task<IReadOnlyList<StoredResource<T>>>> list,
                Func<ResourceScopeRef, ResourceNamespace, string, CancellationToken, Task<StoredResource<T>>> get,
                Func<string, T> create) where T : Resource
            {
                StoredResource<T>? unlisted = null;
                using (context.PushSystem())
                    for (var index = 0; index < 204; index++)
                    {
                        var stored = await resources.PutExactAsync(Owner, create($"store-{index:D3}"), null, true, token);
                        if (index == 0) unlisted = stored;
                        if (hidden.Contains(index) || index == 3)
                        {
                            var target = new ResourceLifecycleTarget(stored.Value.Uid, new(Owner, Namespace, kind, stored.Value.Name));
                            await lifecycle.PutAsync(new(target, IsListed: !hidden.Contains(index), IsDeprecated: index == 3), null, token);
                        }
                    }

                using var ordinary = context.PushInstance(new RequestContext(Guid.NewGuid(), Guid.Empty, Guid.Empty));
                var first = await list(0, 3, token);
                CollectionAssert.AreEqual(new[] { "store-001", "store-003", "store-004" }, first.Select(item => item.Value.Name).ToArray());
                var next = await list(2, 3, token);
                CollectionAssert.AreEqual(new[] { "store-004", "store-005", "store-006" }, next.Select(item => item.Value.Name).ToArray());

                // The endpoints request one extra entry to decide whether to offer a next page.
                var acrossWindow = await list(196, 3, token);
                CollectionAssert.AreEqual(new[] { "store-199", "store-201", "store-202" }, acrossWindow.Select(item => item.Value.Name).ToArray());
                var last = await list(198, 3, token);
                Assert.AreEqual("store-202", last.Single().Value.Name);
                Assert.IsEmpty(await list(199, 3, token));

                var retained = await get(Owner, Namespace, "store-000", token);
                Assert.IsNotNull(unlisted);
                Assert.AreEqual(unlisted.Value.Uid, retained.Value.Uid);
                Assert.AreEqual(unlisted.ETag, retained.ETag);
            }
        }
        finally { directory.Delete(recursive: true); }
    }
}
