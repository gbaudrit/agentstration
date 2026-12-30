using System.Net;
using System.Net.Http.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.AspNetCore;
using Agentstration.Aep.Client;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Agentstration.Aep.Tests;

[TestClass]
public sealed class DeclarativeCatalogueTests
{
    private static readonly AepIssuedStaticBearerCredential Credential = AepStaticBearerCredentials.Generate("catalogue-test");
    private static readonly AepExtensionIdentity Extension = new("catalogue.fixture", "Catalogue fixture", "4.0.0");

    [TestMethod]
    public async Task AuthenticatedReadsReturnIndependentFrozenUnitsAndProfilesWithoutChangingTechnicalDiscovery()
    {
        var generated = "generated native one"u8.ToArray();
        var publication = new AepDeclarativeCataloguePublication("published", "3.0.0", "manifest/catalog.json",
            new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["manifest/catalog.json"] = "generic index"u8.ToArray(),
                ["manifest/first.json"] = generated,
                ["manifest/second.yaml"] = "second native unit"u8.ToArray()
            },
            [new("selective", "1.0.0", "neutral", new Dictionary<string, ReadOnlyMemory<byte>> { ["profile.yaml"] = "one profile"u8.ToArray() }),
             new("other", "7.0.0", "fr-FR", new Dictionary<string, ReadOnlyMemory<byte>> { ["profile.yaml"] = "another profile"u8.ToArray() })]);
        await using var factory = Factory(publication, authenticated: true);
        using var http = factory.CreateClient();
        using var denied = await http.GetAsync(AepDeclarativeCatalogueProtocol.Path);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        generated[0] = 88;
        var client = new AepClient(http, new StaticAepAccessTokenProvider(Credential.AccessToken), expectedExtensionId: Extension.Id);
        var inventory = await client.GetDeclarativeCataloguesAsync();
        var catalogue = inventory!.Catalogues.Single();
        Assert.AreEqual(Extension.Version, inventory.ExtensionVersion);
        Assert.AreEqual("3.0.0", catalogue.Version);
        Assert.AreEqual(2, catalogue.Profiles.Count);
        Assert.AreEqual("fr-FR", catalogue.Profiles[1].Locale);
        var first = catalogue.ManifestFiles.Single(file => file.Path == "manifest/first.json");
        var second = catalogue.ManifestFiles.Single(file => file.Path == "manifest/second.yaml");
        CollectionAssert.AreEqual("generated native one"u8.ToArray(), await client.ReadDeclarativeManifestFileAsync(catalogue, first));
        CollectionAssert.AreEqual("second native unit"u8.ToArray(), await client.ReadDeclarativeManifestFileAsync(catalogue, second));
        var profile = catalogue.Profiles[1];
        CollectionAssert.AreEqual("another profile"u8.ToArray(), await client.ReadDeclarativeProfileFileAsync(catalogue, profile, profile.Files.Single()));
        Assert.IsTrue((await client.GetCapabilitiesAsync()).ContainsKey(AepCapabilityNames.Health));
    }

    [TestMethod]
    public async Task LegacyDiscoveryAndAnExplicitEmptyCatalogueAreDistinct()
    {
        var publication = new AepDeclarativeCataloguePublication("empty", "1.0.0");
        await using var legacy = Factory(publication, authenticated: false);
        using var anonymous = legacy.CreateClient();
        Assert.IsNull(await new AepClient(anonymous).GetDeclarativeCataloguesAsync());
        using var denied = await anonymous.GetAsync(AepDeclarativeCatalogueProtocol.Path);
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);

        await using var enabled = Factory(publication, authenticated: true);
        using var http = enabled.CreateClient();
        var client = new AepClient(http, new StaticAepAccessTokenProvider(Credential.AccessToken));
        var inventory = await client.GetDeclarativeCataloguesAsync();
        Assert.IsNotNull(inventory);
        Assert.IsEmpty(inventory.Catalogues.Single().Profiles);
        Assert.IsEmpty(inventory.Catalogues.Single().ManifestFiles);
    }

    [TestMethod]
    [DataRow("2.0", "/aep/declarative-catalogue")]
    [DataRow("1.0", "/aep/unrelated")]
    public async Task IncompatibleCapabilityNeverFetchesCatalogueContent(string version, string path)
    {
        using var handler = new StubHandler(new(version, path));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var error = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => new AepClient(http).GetDeclarativeCataloguesAsync());
        Assert.AreEqual("declarative_catalogue_incompatible", error.Code);
        Assert.AreEqual(1, handler.Requests);
    }

    [TestMethod]
    public async Task ClientRejectsOverLimitMetadataAndTamperedPinnedBytes()
    {
        using var handler = new StubHandler(new(AepDeclarativeCatalogueProtocol.Version, AepDeclarativeCatalogueProtocol.Path));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://localhost") };
        var client = new AepClient(http);
        var oversized = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => client.GetDeclarativeCataloguesAsync());
        Assert.AreEqual("response_too_large", oversized.Code);

        var file = new AepCatalogueFilePin("unit.json", 4, AepDeclarativeCatalogueProtocol.Digest("good"u8));
        var declared = new AepDeclarativeCatalogueRelease("catalogue", "1.0", file, [file], []);
        var changed = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => client.ReadDeclarativeManifestFileAsync(declared, file));
        Assert.AreEqual("declarative_catalogue_content_mismatch", changed.Code);
    }

    [TestMethod]
    public void TheSameProfileVersionCannotAdvertiseDivergentFrozenFiles()
    {
        var original = new AepCatalogueFilePin("profile.yaml", 1, AepDeclarativeCatalogueProtocol.Digest("A"u8));
        var changed = new AepCatalogueFilePin("profile.yaml", 1, AepDeclarativeCatalogueProtocol.Digest("B"u8));
        var alpha = new AepCatalogueProfilePin("profile", "1.0.0", "neutral", "profiles/profile/1.0.0/neutral",
            AepDeclarativeCatalogueProtocol.ProfileDigest([original]), [original]);
        var beta = alpha with { Digest = AepDeclarativeCatalogueProtocol.ProfileDigest([changed]), Files = [changed] };
        Assert.IsFalse(AepDeclarativeCatalogueProtocol.IsValid(new(Extension.Id, Extension.Version,
            [new("catalogue", "1.0", null, [], [alpha]), new("catalogue", "2.0", null, [], [beta])])));
    }

    private static WebApplicationFactory<global::Program> Factory(AepDeclarativeCataloguePublication publication, bool authenticated) =>
        new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddAgentstrationAep(options => options.Extension = Extension);
            services.AddDeclarativeCatalogue(publication);
            if (authenticated)
                services.AddAepStaticBearerAuthentication(options => options.AddToken(Credential.TokenId, Credential.ClientId, Credential.AccessToken));
        }));

    private sealed class StubHandler(AepCapabilityDescriptor capability) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            HttpContent content = request.RequestUri!.AbsolutePath switch
            {
                AepProtocol.DiscoveryPath => JsonContent.Create(new AepManifest(AepProtocol.Version, Extension,
                    new Dictionary<string, AepCapabilityDescriptor> { [AepDeclarativeCatalogueProtocol.Capability] = capability }, new AepContributions([])),
                    options: AepProtocol.JsonOptions),
                AepDeclarativeCatalogueProtocol.Path => new ByteArrayContent(new byte[AepDeclarativeCatalogueProtocol.MaximumMetadataBytes + 1]),
                _ => new ByteArrayContent("evil"u8.ToArray())
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}
