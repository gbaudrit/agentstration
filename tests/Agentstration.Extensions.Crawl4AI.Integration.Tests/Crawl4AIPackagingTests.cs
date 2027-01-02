using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Infrastructure.Bootstrap;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Agentstration.Extensions.Crawl4AI.Tests;

[TestClass]
public sealed class Crawl4AIPackagingTests
{
    [TestMethod]
    public async Task ProtectedManifestUsesIndependentAssemblyVersionAndOriginalContribution()
    {
        var directory = Path.Combine(Path.GetTempPath(), "crawl4ai-packaging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var keyFile = Path.Combine(directory, "key");
        var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));
        await File.WriteAllTextAsync(keyFile, key);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        try
        {
            await using var host = new WebApplicationFactory<Agentstration.Extensions.Crawl4AI.Crawl4AiOptions>().WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Aep:EnrollmentMode", "SharedKeyFile");
                builder.UseSetting("Aep:SharedKeyFile:Path", keyFile);
                builder.UseSetting("Crawl4AI:AllowedDomains:0", "fixture.example.test");
            });
            using var http = host.CreateClient();
            Assert.AreEqual(HttpStatusCode.OK, (await http.GetAsync("/health")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await http.GetAsync(AepProtocol.DiscoveryPath)).StatusCode);
            using var anonymousCatalogue = await http.GetAsync(AepDeclarativeCatalogueProtocol.Path);
            Assert.AreEqual(HttpStatusCode.Unauthorized, anonymousCatalogue.StatusCode);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "invalid-proof");
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await http.GetAsync(AepProtocol.DiscoveryPath)).StatusCode);
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            var client = new AepClient(http);
            var manifest = await client.DiscoverAsync();
            Assert.AreEqual("Agentstration.Extensions.Crawl4AI", manifest.Extension.Id);
            Assert.AreEqual("0.1.0", manifest.Extension.Version);
            Assert.AreEqual(typeof(Agentstration.Extensions.Crawl4AI.Crawl4AiOptions).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0], manifest.Extension.Version);
            Assert.AreEqual(AepProtocol.Version, manifest.ProtocolVersion);
            Assert.IsTrue(manifest.Contributions.Tools!.Any(value => value.Id == "crawl4ai.web.fetch"));
            Assert.IsTrue(manifest.Capabilities.ContainsKey(AepDeclarativeCatalogueProtocol.DataSourceProfilesCapability));
            using var descriptor = await http.GetAsync(AepProtocol.DiscoveryPath);
            descriptor.EnsureSuccessStatusCode();
            using var wire = JsonDocument.Parse(await descriptor.Content.ReadAsStreamAsync());
            Assert.IsFalse(wire.RootElement.GetProperty("contributions").TryGetProperty("dataSourceProfileBundles", out _));
            var legacy = HistoricalCrawl4AiBundle.Create();

            var inventory = await client.GetDeclarativeCataloguesAsync();
            Assert.IsNotNull(inventory);
            Assert.AreEqual(manifest.Extension.Version, inventory.ExtensionVersion);
            CollectionAssert.AreEquivalent(new[] { "1.0.0", "1.1.0", "1.2.0", "1.3.0", "1.4.0" }, inventory.Catalogues.Select(value => value.Version).ToArray());
            var release = inventory.Catalogues.Single(value => value.Version == "1.0.0");
            Assert.AreEqual("crawl4ai", release.Namespace);
            Assert.AreEqual("sha256:f003fa6e1f3fb88718dbf525304c275ca4c3ea8bfeec3d196e308de11afa5449",
                AepDeclarativeCatalogueProtocol.ReleaseDigest(release));
            var profile = release.Profiles.Single();
            Assert.AreEqual("crawl4ai-transfer", profile.Name);
            Assert.AreEqual("1.0.0", profile.Version);
            Assert.AreEqual("neutral", profile.Locale);
            CollectionAssert.AreEqual(new[] { "10-transfer-flow.yaml", "profile.yaml" }, profile.Files.Select(file => file.Path).ToArray());
            Assert.AreEqual(AepDeclarativeCatalogueProtocol.ProfileDigest(profile.Files), profile.Digest);
            var description = await client.ReadDeclarativeProfileFileAsync(release, profile, profile.Files.Single(file => file.Path == "profile.yaml"));
            StringAssert.Contains(Encoding.UTF8.GetString(description), "targetScope: instance");
            var transfer = await client.ReadDeclarativeProfileFileAsync(release, profile, profile.Files.Single(file => file.Path == "10-transfer-flow.yaml"));
            var existingTransfer = legacy.ResourceManifests.Single(value => value.Contains("name: crawl4ai-web-transfer-chunk", StringComparison.Ordinal));
            Assert.AreEqual(existingTransfer.ReplaceLineEndings("\n").Replace(
                "resourceId: crawl4ai-web-acquisition, version: 1.0.0", "resourceId: crawl4ai-web-acquisition, version: 1.0.0, scopeRef: /instance",
                StringComparison.Ordinal), Encoding.UTF8.GetString(transfer));

            var acquisitionRelease = inventory.Catalogues.Single(value => value.Version == "1.1.0");
            Assert.AreEqual("crawl4ai", acquisitionRelease.Namespace);
            var acquisitionProfile = acquisitionRelease.Profiles.Single();
            Assert.AreEqual("crawl4ai-acquisition", acquisitionProfile.Name);
            Assert.AreEqual("1.0.0", acquisitionProfile.Version);
            Assert.AreEqual("neutral", acquisitionProfile.Locale);
            CollectionAssert.AreEqual(new[] { "10-acquisition-flow.yaml", "profile.yaml" }, acquisitionProfile.Files.Select(file => file.Path).ToArray());
            var acquisition = await client.ReadDeclarativeProfileFileAsync(acquisitionRelease, acquisitionProfile,
                acquisitionProfile.Files.Single(file => file.Path == "10-acquisition-flow.yaml"));
            var existingAcquisition = legacy.ResourceManifests.Single(value => value.Contains("flow.contract: datasource.acquisition/v1", StringComparison.Ordinal));
            Assert.AreEqual(existingAcquisition.ReplaceLineEndings("\n")
                .Replace("toolSet: { resourceId: crawl4ai-web-acquisition, version: 1.0.0 }",
                    "toolSet: { resourceId: crawl4ai-web-acquisition, version: 1.0.0, scopeRef: /instance, namespace: default }", StringComparison.Ordinal)
                .Replace("flow: { resourceId: crawl4ai-web-transfer-chunk, versionStrategy: exact, version: 1.0.0 }",
                    "flow: { resourceId: crawl4ai-web-transfer-chunk, versionStrategy: exact, version: 1.0.0, scopeRef: /instance, namespace: default }", StringComparison.Ordinal)
                .Replace("flow: { resourceId: artifact-storage-filesystem-write-builtin, scopeRef: /instance, versionStrategy: exact, version: 1.0.0 }",
                    "flow: { resourceId: artifact-storage-filesystem-write-builtin, scopeRef: /instance, versionStrategy: exact, version: 1.0.0, namespace: default }", StringComparison.Ordinal),
                Encoding.UTF8.GetString(acquisition));

            var dataSources = inventory.Catalogues.Single(value => value.Version == "1.2.0");
            Assert.AreEqual("crawl4ai", dataSources.Namespace);
            Assert.AreEqual("catalogue.json", dataSources.ManifestIndex?.Path);
            var profilePin = dataSources.ManifestFiles.Single(file => file.Path == "manifests/crawl4ai-web.json");
            Assert.AreEqual("sha256:2f3776991b1f02d122fc550d9522af0f5f7025a7c9b046a27c31c17c850c4f05", profilePin.Digest);
            using var nativeProfile = JsonDocument.Parse(await client.ReadDeclarativeManifestFileAsync(dataSources, profilePin));
            Assert.AreEqual("DataSourceProfile", nativeProfile.RootElement.GetProperty("kind").GetString());
            CollectionAssert.AreEqual(new[] { "crawl", "read", "delete", "provider" },
                nativeProfile.RootElement.GetProperty("bindings").EnumerateArray().Select(value => value.GetProperty("name").GetString()).ToArray());

            var toolSets = inventory.Catalogues.Single(value => value.Version == "1.3.0");
            var toolSetPin = toolSets.ManifestFiles.Single(file => file.Path == "manifests/crawl4ai-web-acquisition.json");
            using var toolSet = JsonDocument.Parse(await client.ReadDeclarativeManifestFileAsync(toolSets, toolSetPin));
            Assert.AreEqual("ToolSet", toolSet.RootElement.GetProperty("kind").GetString());
            var definition = toolSet.RootElement.GetProperty("definition");
            Assert.IsTrue(definition.GetProperty("publish").GetBoolean());
            CollectionAssert.AreEqual(new[] { "crawl", "read", "delete" }, definition.GetProperty("members").EnumerateArray()
                .Select(member => member.GetProperty("tool").GetProperty("binding").GetString()).ToArray());

            var scoped = inventory.Catalogues.Single(value => value.Version == "1.4.0");
            var scopedFile = scoped.ManifestFiles.Single(value => value.Path == "manifests/crawl4ai-web.json");
            using var scopedDataSource = JsonDocument.Parse(await client.ReadDeclarativeManifestFileAsync(scoped, scopedFile));
            var flow = scopedDataSource.RootElement.GetProperty("definition").GetProperty("acquisitionFlow");
            Assert.AreEqual("default", flow.GetProperty("namespace").GetString());
            Assert.AreEqual("1.0.0", flow.GetProperty("version").GetString());
            Assert.IsFalse(flow.TryGetProperty("scopeRef", out _));
            Assert.HasCount(2, scoped.Profiles);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
