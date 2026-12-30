using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Agentstration.Aep.Abstractions;
using Agentstration.Aep.Client;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Extensions.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class AepDeclarativeCatalogueReaderTests
{
    private const string ExtensionId = "extension.catalogue";
    private const string Kind = "FixtureResource";
    private static readonly Guid Instance = Guid.Parse("143167b1-0c55-4827-9210-78055b2b6555");
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("26b85fc8-5af5-4db4-b156-045531668d2c"));
    private static readonly Uri Endpoint = new("http://localhost/");

    [TestMethod]
    public async Task AepSharesNativeManifestValidationAndReadsPinnedProfileFiles()
    {
        using var fixture = new Fixture();
        var overview = await fixture.Reader.BrowseAsync(new() { Id = ExtensionId, InstanceId = Instance }, Scope, default);
        Assert.IsNotNull(overview);
        Assert.AreEqual(0, fixture.Transport.ContentRequests);
        Assert.AreEqual(Instance, overview.Installation.InstanceId);
        var selection = new AepCatalogueSelection(overview.Installation, "units", "7.0.0",
            AepDeclarativeCatalogueProtocol.ReleaseDigest(overview.Catalogues.Catalogues.Single()));
        var catalogue = fixture.Reader.OpenManifestCatalogue(selection);
        var index = await catalogue.BrowseAsync(default);
        var unit = await catalogue.GetAsync(index.Pin, index.Entries.Single().Identity, default);
        Assert.AreEqual($"aep.{ExtensionId}", unit.Catalog.Identity.Provider);
        Assert.AreEqual("native content", unit.Manifest.GetProperty("definition").GetProperty("label").GetString());

        var profile = overview.Catalogues.Catalogues.Single().Profiles.Single();
        var prepared = await fixture.Reader.ReadProfileAsync(selection, new(profile.Name, profile.Version, profile.Locale, profile.Digest), default);
        Assert.AreEqual("choice", prepared.Profile.Name);
        Assert.AreEqual("2.0.0", prepared.Profile.Version);
        Assert.AreEqual("profile-entry", prepared.Resources.Single().Metadata.Name);
        Assert.AreEqual("aep.extension.other", prepared.Profile.UnitRoots!.Single().Pin.Reference.Catalog.Provider);
        CollectionAssert.AreEqual(new[] { "profile.yaml", "resources.yaml" }, prepared.Files.Select(file => file.Pin.Path).ToArray());
        Assert.AreEqual(5, fixture.Transport.ContentRequests);
    }

    [TestMethod]
    public async Task AChangedNativeRegistrationFailsBeforeAnyNewEndpointRead()
    {
        using var fixture = new Fixture();
        var overview = await fixture.Reader.BrowseAsync(new() { Id = ExtensionId, InstanceId = Instance }, Scope, default);
        Assert.IsNotNull(overview);
        var requests = fixture.Transport.Requests;
        fixture.RegistrationRevision = "changed-registration";

        var catalogue = fixture.Reader.OpenManifestCatalogue(new(overview.Installation, "units", "7.0.0",
            AepDeclarativeCatalogueProtocol.ReleaseDigest(overview.Catalogues.Catalogues.Single())));
        var failure = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => catalogue.BrowseAsync(default));

        Assert.AreEqual("aep_catalogue_installation_changed", failure.Code);
        Assert.AreEqual(requests, fixture.Transport.Requests);
    }

    [TestMethod]
    public async Task AChangedReleaseFingerprintFailsBeforeReadingAnyCatalogueFile()
    {
        using var fixture = new Fixture();
        var overview = await fixture.Reader.BrowseAsync(new() { Id = ExtensionId, InstanceId = Instance }, Scope, default);
        Assert.IsNotNull(overview);
        var catalogue = fixture.Reader.OpenManifestCatalogue(new(overview.Installation, "units", "7.0.0",
            AepDeclarativeCatalogueProtocol.Digest("different release"u8)));

        var failure = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => catalogue.BrowseAsync(default));

        Assert.AreEqual("aep_catalogue_unavailable", failure.Code);
        Assert.AreEqual(0, fixture.Transport.ContentRequests);
    }

    private sealed class Fixture : IDisposable
    {
        private static readonly Guid RegistrationUid = Guid.Parse("07546627-164a-43e4-8aba-4a675704bfdc");
        private static readonly Guid EnrollmentUid = Guid.Parse("351ca0cc-adb4-4604-ad51-e0b1514e6f4a");
        public CatalogueTransport Transport { get; } = new();
        public AepDeclarativeCatalogueReader Reader { get; }
        public string RegistrationRevision { get; set; } = "registration";

        public Fixture()
        {
            var store = new Mock<IResourceStore>(MockBehavior.Strict);
            var registration = new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Uid = RegistrationUid,
                Generation = 2,
                ScopeRef = Scope,
                Metadata = new() { Name = "fixture" },
                Definition = new()
                {
                    DisplayName = "Fixture",
                    Endpoint = Endpoint,
                    ExpectedExtensionId = ExtensionId,
                    AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
                    EnrollmentMode = AepEnrollmentMode.SharedKeyFile,
                    Credential = new("fixture-credential", Scope, ResourceNamespace.Default)
                }
            };
            var enrollment = new AepEnrollmentRequestResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.AepEnrollmentRequest,
                Uid = EnrollmentUid,
                Generation = 3,
                ScopeRef = ResourceScopeRef.Instance,
                Metadata = new() { Name = Instance.ToString("N") },
                Definition = new()
                {
                    InstanceId = Instance,
                    ExtensionId = ExtensionId,
                    ExtensionName = "Fixture",
                    ExtensionVersion = "4.0.0",
                    Endpoint = Endpoint,
                    TargetScopeRef = Scope,
                    RegistrationName = registration.Name,
                    EnrollmentMode = AepEnrollmentMode.SharedKeyFile,
                    State = AepEnrollmentState.Available
                }
            };
            store.Setup(value => value.ListVisibleAsync<ExtensionRegistrationResource>(Scope, ExtensionKinds.ExtensionRegistration,
                    0, 1000, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => [new(registration, RegistrationRevision, DateTimeOffset.UnixEpoch)]);
            store.Setup(value => value.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance, ExtensionKinds.AepEnrollmentRequest,
                    0, 1000, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new(enrollment, "enrollment", DateTimeOffset.UnixEpoch)]);
            var scopes = new Mock<IResourceScopeOperations>(MockBehavior.Strict);
            Authorize<AepCatalogueOverview?>(scopes);
            Authorize<ResourceManifestCatalogIndex>(scopes);
            Authorize<CatalogResourceManifest>(scopes);
            Authorize<AepCatalogueProfile>(scopes);
            var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
            factory.Setup(value => value.CreateClient(AepDeclarativeCatalogueReader.HttpClientName)).Returns(() => new HttpClient(Transport, false));
            var secrets = new Mock<ISecretResolver>(MockBehavior.Strict);
            secrets.Setup(value => value.ResolveAsync(It.IsAny<SecretReference>(), It.IsAny<SecretResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ResolvedSecret(new(ResourceNamespace.Default, "Secret", "fixture-credential"),
                    new(ResourceNamespace.Default, "Vault", "fixture-vault"), new("synthetic authentication fixture"u8)));
            Reader = new(new(store.Object, []), scopes.Object, factory.Object, secrets.Object, new(), new([new NativeValidator()]));
        }

        private static void Authorize<T>(Mock<IResourceScopeOperations> scopes) => scopes.Setup(value => value.WriteAsync(
                ExtensionKinds.ExtensionRegistration, Scope, AuthorizationPermissions.ResourcesRead,
                It.IsAny<Func<CancellationToken, Task<T>>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ResourceScopeRef _, string _, Func<CancellationToken, Task<T>> operation, CancellationToken token) => operation(token));

        public void Dispose() => Transport.Dispose();
    }

    private sealed class CatalogueTransport : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
        private readonly AepDeclarativeCatalogueInventory inventory;
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        public int Requests { get; private set; }
        public int ContentRequests { get; private set; }

        public CatalogueTransport()
        {
            var unit = JsonSerializer.SerializeToElement(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind,
                Metadata = new { Name = "unit" },
                Definition = new { Label = "native content" }
            }, Json);
            var raw = Encoding.UTF8.GetBytes(unit.GetRawText());
            var index = JsonSerializer.SerializeToUtf8Bytes(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ResourceManifestCatalogContract.Kind,
                Metadata = new { Name = "units" },
                Definition = new
                {
                    Entries = new[] { new ResourceManifestCatalogEntry
                    {
                        Identity = new(Kind, ResourceNamespace.Default, "unit", "1.0.0"), Path = "unit.json",
                        ContentDigest = ResourceManifestCatalogReader.Digest(raw), CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(unit)
                    } }
                }
            }, Json);
            var indexPin = Add("catalog.json", index);
            var unitPin = Add("unit.json", raw);
            var profileRoot = "profiles/choice/2.0.0/neutral";
            var descriptor = JsonSerializer.SerializeToUtf8Bytes(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = "BootstrapProfile",
                Metadata = new { Name = "choice" },
                Definition = new
                {
                    Version = "2.0.0",
                    UnitRoots = new[] { new BootstrapProfileUnitRoot(new(
                        new(new("aep.extension.other", "foreign"), new(Kind, ResourceNamespace.Default, "independent", "1.0.0")),
                        indexPin.Digest, unitPin.Digest, ResourceManifestCatalogReader.CanonicalDigest(unit))) }
                }
            }, Json);
            AepCatalogueFilePin[] profileFiles =
            [
                Add("profile.yaml", descriptor, profileRoot),
                Add("resources.yaml", "{\"apiVersion\":\"agentstration.io/v1\",\"kind\":\"FixtureResource\",\"metadata\":{\"name\":\"profile-entry\"},\"definition\":{\"label\":\"root\"}}"u8.ToArray(), profileRoot)
            ];
            inventory = new(ExtensionId, "4.0.0", [new("units", "7.0.0", indexPin, [indexPin, unitPin],
                [new("choice", "2.0.0", "neutral", profileRoot, AepDeclarativeCatalogueProtocol.ProfileDigest(profileFiles), profileFiles)])]);
        }

        private AepCatalogueFilePin Add(string path, byte[] bytes, string? root = null)
        {
            files.Add(root is null ? path : $"{root}/{path}", bytes);
            return new(path, bytes.Length, AepDeclarativeCatalogueProtocol.Digest(bytes));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
            Requests++;
            HttpContent content;
            switch (request.RequestUri!.AbsolutePath)
            {
                case AepProtocol.DiscoveryPath:
                    content = JsonContent.Create(new AepManifest(AepProtocol.Version, new(ExtensionId, "Fixture", "4.0.0"),
                        new Dictionary<string, AepCapabilityDescriptor>
                        { [AepDeclarativeCatalogueProtocol.Capability] = new(AepDeclarativeCatalogueProtocol.Version, AepDeclarativeCatalogueProtocol.Path) },
                        new AepContributions([])), options: AepProtocol.JsonOptions);
                    break;
                case AepDeclarativeCatalogueProtocol.Path:
                    content = JsonContent.Create(inventory, options: AepProtocol.JsonOptions);
                    break;
                default:
                    Assert.AreEqual(AepDeclarativeCatalogueProtocol.ContentPath, request.RequestUri.AbsolutePath);
                    ContentRequests++;
                    var entry = files.Single(item => request.RequestUri.Query.Contains($"&path={Uri.EscapeDataString(item.Key)}&", StringComparison.Ordinal));
                    content = new ByteArrayContent(entry.Value);
                    break;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class NativeValidator : IResourceManifestDefinitionValidator
    {
        public string Kind => AepDeclarativeCatalogueReaderTests.Kind;
        public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) =>
            definition.GetProperty("label").ValueKind == JsonValueKind.String ? [] : [new("native_shape_invalid", "A native label is required.")];
    }
}
