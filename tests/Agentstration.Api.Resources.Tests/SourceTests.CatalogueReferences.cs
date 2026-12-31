using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Sources;
using Agentstration.Parameters;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class SourceTests
{
    [TestMethod]
    public async Task TypedReferencesAndGetRoutesUseExactCataloguePinsWithoutWritesAsync()
    {
        var root = Directory.CreateTempSubdirectory("agentstration-catalogue-routes-");
        try
        {
            var database = Path.Combine(root.FullName, "control-plane.db");
            var archives = Path.Combine(root.FullName, "source-snapshots");
            var directory = root.CreateSubdirectory("resource-manifests");
            var definitions = directory.CreateSubdirectory("definitions");
            const string text = "Exact reference fixture";
            var unit = UnitManifestPublication(text);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "catalog.yaml"), unit.Catalog);
            await File.WriteAllTextAsync(Path.Combine(definitions.FullName, "caption.json"), unit.Manifest);

            await using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("Agentstration:Testing:ApiOnly", "true");
                builder.UseSetting("Logging:LogLevel:Default", "Warning");
                builder.UseSetting("Data:Directory", root.FullName);
                builder.UseSetting("Data:ControlPlanePath", database);
                builder.UseSetting("Agentstration:Authentication:DevelopmentGrantPlatformAdministrator", "false");
                builder.UseSetting("Agentstration:Bootstrap:InitialBootstrapEnabled", "false");
            });
            using var client = application.CreateClient();

            var scope = ResourceScopeRef.Instance;
            RetainedFixturePublication published;
            await using (var fixture = await Fixture.CreateAsync(database, artifacts: new FileSystemSourceSnapshotArtifactStore(archives)))
            {
                using var system = fixture.Context.PushSystem();
                await fixture.CreateSourceProviderAsync();
                var version = await SeedFixtureSourceAsync(fixture, scope);
                published = await PublishFixtureUnitAsync(fixture, scope, version, "typed-reference", "1.0.0", text, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
                var local = OpenLocalCatalog(directory.FullName);
                var localIndex = await local.BrowseAsync(default);
                var identity = published.Entry.Identity;
                var localRef = new ResourceCatalogReference(localIndex.Pin.Identity, identity);
                var sourceRef = new ResourceCatalogReference(published.Catalog.Identity, identity);
                var fromLocal = await local.GetAsync(localRef, localIndex.Pin.IndexDigest, default);
                var fromSource = await fixture.ResourceManifests.GetAsync(published.Selection, sourceRef, published.Catalog.IndexDigest, default);
                Assert.AreEqual(fromLocal.Entry.ContentDigest, fromSource.Resource.Entry.ContentDigest);
                Assert.AreEqual(fromLocal.Entry.CanonicalDigest, fromSource.Resource.Entry.CanonicalDigest);
                Assert.AreEqual(identity, fromSource.Resource.Entry.Identity);
                Assert.AreEqual(ResourceManifestCatalogContract.CanonicalFormat, fromSource.Resource.CanonicalFormat);
                Assert.AreEqual(published.SourceUid, fromSource.Provenance.SourceUid);
                Assert.AreEqual(published.Artifact.Sha256, fromSource.Provenance.SnapshotDigest);

                var wrongLocal = await Assert.ThrowsExactlyAsync<ResourceValidationException>(() =>
                    local.GetAsync(sourceRef, localIndex.Pin.IndexDigest, default));
                Assert.AreEqual("manifest_catalog_pin_mismatch", wrongLocal.Issues.Single().Code);
                var wrongSource = await Assert.ThrowsExactlyAsync<SourceValidationException>(() =>
                    fixture.ResourceManifests.GetAsync(published.Selection, localRef, published.Catalog.IndexDigest, default));
                Assert.AreEqual("manifest_catalog_pin_mismatch", wrongSource.Code);
            }

            var request = published.Selection;
            var entry = published.Entry.Identity;
            var exactPath = $"/manifests/{entry.Kind}/{entry.Namespace.Value}/{entry.Name}/{entry.Version}";
            var localPath = "/api/resource-manifest-catalog" + exactPath;
            var sourcePath = $"/api/sources/{request.SourcePublisher}/{request.SourceName}/versions/{request.SourceVersionUid:D}/channels/{request.Channel}/snapshots/{request.SnapshotUid:D}/catalogs/{request.CatalogName}" + exactPath;
            string SourceQuery(string digest, string locale) =>
                $"?scopeRef={Uri.EscapeDataString(scope.Value)}&indexDigest={Uri.EscapeDataString(digest)}&locale={locale}";
            var selectedSourcePath = sourcePath + SourceQuery(published.Catalog.IndexDigest, entry.Locale);

            using var deniedLocal = await client.GetAsync("/api/resource-manifest-catalog");
            using var deniedSource = await client.GetAsync(selectedSourcePath);
            Assert.AreEqual(HttpStatusCode.Forbidden, deniedLocal.StatusCode);
            Assert.AreEqual(HttpStatusCode.Forbidden, deniedSource.StatusCode);
            Assert.IsFalse(deniedLocal.Headers.Contains("X-Agentstration-Installation-Uid"));

            var caller = await client.GetFromJsonAsync<ConsoleContextView>("/api/identity/context");
            Assert.IsNotNull(caller);
            var identityStore = application.Services.GetRequiredService<IIdentityStore>();
            await identityStore.AddPlatformAdministratorAsync(new(caller.Context.PrincipalId, DateTimeOffset.UnixEpoch), default);

            using var localBrowse = await client.GetAsync("/api/resource-manifest-catalog");
            localBrowse.EnsureSuccessStatusCode();
            var installation = await application.Services.GetRequiredService<IInstallationIdentity>().ReadAsync(default);
            Assert.AreEqual(installation.Value.ToString("D"), localBrowse.Headers.GetValues("X-Agentstration-Installation-Uid").Single());
            var index = await localBrowse.Content.ReadFromJsonAsync<ResourceManifestCatalogIndex>();
            Assert.IsNotNull(index);
            var localQuery = $"?catalogName={index.Pin.Identity.Name}&indexDigest={Uri.EscapeDataString(index.Pin.IndexDigest)}";
            var localJson = await client.GetFromJsonAsync<JsonElement>(localPath + localQuery + $"&locale={entry.Locale}");
            var sourceJson = await client.GetFromJsonAsync<JsonElement>(selectedSourcePath);
            CollectionAssert.AreEquivalent(new[] { "catalog", "entry", "canonicalFormat", "manifest" },
                localJson.EnumerateObject().Select(property => property.Name).ToArray());
            CollectionAssert.AreEquivalent(new[] { "provenance", "resource" }, sourceJson.EnumerateObject().Select(property => property.Name).ToArray());
            var sourceResource = sourceJson.GetProperty("resource");
            CollectionAssert.AreEquivalent(new[] { "catalog", "entry", "canonicalFormat", "manifest" },
                sourceResource.EnumerateObject().Select(property => property.Name).ToArray());
            Assert.AreEqual(text, localJson.GetProperty("manifest").GetProperty("definition").GetProperty("value").GetString());
            Assert.AreEqual(text, sourceResource.GetProperty("manifest").GetProperty("definition").GetProperty("value").GetString());
            Assert.AreEqual(published.Entry.CanonicalDigest, sourceResource.GetProperty("entry").GetProperty("canonicalDigest").GetString());
            Assert.AreEqual(request.SnapshotUid, sourceJson.GetProperty("provenance").GetProperty("snapshotUid").GetGuid());

            using var missingLocale = await client.GetAsync(localPath + localQuery);
            using var staleSource = await client.GetAsync(sourcePath + SourceQuery(published.Entry.ContentDigest, entry.Locale));
            Assert.AreEqual(HttpStatusCode.NotFound, missingLocale.StatusCode);
            Assert.AreEqual(HttpStatusCode.UnprocessableEntity, staleSource.StatusCode);

            using var observer = application.Services.GetRequiredService<IRequestContextScopeFactory>().PushSystem();
            var store = application.Services.GetRequiredService<IResourceStore>();
            Assert.IsNull(await store.GetExactAsync<ParameterResource>(new(scope, entry.Namespace, entry.Kind, entry.Name), default));
            CollectionAssert.AreEqual(new[] { published.Artifact.StorageKey }, Directory.GetFiles(archives).Select(Path.GetFileName).ToArray());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(recursive: true);
        }
    }
}
