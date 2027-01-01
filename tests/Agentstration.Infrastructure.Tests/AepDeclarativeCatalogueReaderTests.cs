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
using Agentstration.Infrastructure.Provisioning;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Secrets.Abstractions;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed partial class AepDeclarativeCatalogueReaderTests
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
    public async Task SelectionCatalogueReturnsExactPinsUsingOnlyTheManifestIndex()
    {
        using var fixture = new Fixture();
        var selection = await fixture.Reader.BrowseSelectionAsync(new(Target, ExtensionId, Instance), Scope,
            new(Guid.NewGuid(), Target.TenantId!.Value, Scope.TargetId!.Value), default);
        Assert.AreEqual(1, fixture.Transport.ContentRequests);
        var offeredUnit = selection.Units.Single();
        var offeredProfile = selection.Profiles.Single();
        Assert.AreEqual(Target, offeredProfile.Target);
        Assert.AreEqual(offeredUnit.Aep, offeredProfile.Enrolled!.Catalogue);
        Assert.IsNull(offeredUnit.ProvisionalAep);
        Assert.IsNull(offeredProfile.Provisional);

        var (unit, profile) = await VerifiedPinsAsync(fixture);
        Assert.AreEqual(unit, offeredUnit);
        Assert.AreEqual(profile.Aep, offeredProfile.Enrolled);
    }

    [TestMethod]
    [DataRow("registration")]
    [DataRow("enrollment")]
    public async Task UnlistedInstallationIsUnavailableForNewSelectionAndKeepsPinnedAepReads(string unlisted)
    {
        using var fixture = new Fixture();
        var (_, profile) = await VerifiedPinsAsync(fixture);
        fixture.Unlisted = unlisted;
        var originalRequests = fixture.Transport.Requests;
        var failure = await Assert.ThrowsExactlyAsync<AepProtocolException>(() =>
            fixture.Reader.BrowseSelectionAsync(new(Target, ExtensionId, Instance), Scope,
                new(Guid.NewGuid(), Target.TenantId!.Value, Scope.TargetId!.Value), default));
        Assert.AreEqual("aep_catalogue_installation_unavailable", failure.Code);
        Assert.AreEqual(originalRequests, fixture.Transport.Requests);
        var pinned = profile.Aep!;
        var publication = pinned.Catalogue;
        var overview = await fixture.Reader.BrowseAsync(new() { Id = ExtensionId, InstanceId = Instance }, Scope, default);
        Assert.IsNotNull(overview);
        var selected = new AepCatalogueSelection(overview.Installation, publication.Namespace, publication.Version, publication.Digest);
        var retained = await fixture.Reader.ReadProfileAsync(selected, new(pinned.Name, pinned.Version, pinned.Locale, pinned.Digest), default);
        Assert.AreEqual(profile.Digest, retained.Profile.Digest);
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

    [TestMethod]
    public async Task PreviewComposesVerifiedAepProfilesAndUnitsWithLocalAndSourceProfiles()
    {
        using var fixture = new Fixture(ProfileUnit.None);
        using var composition = new CompositionFixture(fixture);
        var (unit, profile) = await VerifiedPinsAsync(fixture);
        var local = await composition.AddProfileAsync("local-profile", "local-entry");
        var source = await composition.AddProfileAsync("source-profile", "source-entry", source: true);

        var selection = Select([local, profile, source], [unit]);
        var preview = await composition.Service.PreviewAsync(selection, default);

        CollectionAssert.AreEqual(new[] { "local-profile", "choice", "source-profile" }, preview.Profiles.Select(item => item.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "local-entry", "profile-entry", "source-entry", "unit" }, preview.Resources.Select(item => item.Name).ToArray());
        var evidence = preview.Composition!;
        var aep = evidence.Profiles[1].Aep!;
        Assert.AreEqual(profile.Aep, aep.Pin);
        CollectionAssert.AreEqual(new[] { "profile.yaml", "resources.yaml" }, aep.Files.Select(file => file.Path).ToArray());
        Assert.AreEqual(profile.Aep!.Digest, AepDeclarativeCatalogueProtocol.ProfileDigest(aep.Files
            .Select(file => new AepCatalogueFilePin(file.Path, file.Length, file.Digest)).ToArray()));
        Assert.AreEqual(profile.Digest, evidence.Profiles[1].ContentDigest);
        Assert.AreEqual(unit.Aep, evidence.Roots[^1].Catalog!.Aep);
        Assert.AreEqual(unit.ContentDigest, evidence.Roots[^1].ContentDigest);
        Assert.AreEqual("unit.json", evidence.Roots[^1].ManifestPath);
        Assert.IsNotNull(evidence.Profiles[2].Source);
        Assert.IsTrue(preview.Resources.All(resource => resource.Disposition == BootstrapResourceDisposition.Create));
        Assert.AreEqual(4, composition.Handler.Plans);

        var execution = await composition.Service.ExecuteAsync(selection, default);
        Assert.IsNotNull(execution.Error);
        Assert.AreEqual(0, execution.Resources.Count);
        Assert.AreEqual(0, composition.Handler.Applications);
    }

    [TestMethod]
    public async Task ProfileSelectsItsOwnReleaseUnitByLogicalPinWithoutEmbeddingTheReleaseDigest()
    {
        using var fixture = new Fixture(ProfileUnit.SameRelease);
        using var composition = new CompositionFixture(fixture);
        var (unit, profile) = await VerifiedPinsAsync(fixture);

        var preview = await composition.Service.PreviewAsync(Select([profile], []), default);

        CollectionAssert.AreEqual(new[] { "profile-entry", "unit" }, preview.Resources.Select(item => item.Name).ToArray());
        var authored = preview.Profiles.Single().UnitRoots!.Single().Pin;
        Assert.AreEqual(unit with { Aep = null }, authored);
        var evidence = preview.Composition!;
        Assert.AreEqual(unit, evidence.Profiles.Single().UnitRoots.Single().Pin);
        Assert.AreEqual(unit, evidence.Roots[^1].Catalog);
        Assert.AreEqual("unit.json", evidence.Roots[^1].ManifestPath);
        Assert.AreEqual(0, composition.Handler.Applications);
    }

    [TestMethod]
    public async Task SameReleaseProfileUnitMustMatchTheNativeCatalogueName()
    {
        using var fixture = new Fixture(ProfileUnit.WrongCatalogue);
        using var composition = new CompositionFixture(fixture);
        var (_, profile) = await VerifiedPinsAsync(fixture);
        var requests = fixture.Transport.ContentRequests;

        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => composition.Service.PreviewAsync(Select([profile], []), default));

        Assert.AreEqual(requests + 3, fixture.Transport.ContentRequests);
        Assert.AreEqual(0, composition.Handler.Applications);
    }

    [TestMethod]
    public async Task AForeignProfileUnitRequiresOneExplicitExactConcretePin()
    {
        using var fixture = new Fixture();
        using var composition = new CompositionFixture(fixture);
        var (_, profile) = await VerifiedPinsAsync(fixture);

        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => composition.Service.PreviewAsync(Select([profile], []), default));

        var owner = profile.Aep!.Catalogue;
        var authored = new BootstrapCatalogUnitPin(new(new("aep.extension.other", "foreign"), new(Kind, ResourceNamespace.Default,
            "independent", "1.0.0")), owner.Digest, owner.Digest, owner.Digest);
        var selected = authored with
        {
            Aep = owner with { Installation = owner.Installation with { ExtensionId = "extension.other" } }
        };
        var roots = BootstrapAepCompositionReader.ResolveProfileUnitRoots([new(authored)], owner, owner.Digest, [selected]);
        Assert.AreEqual(selected, roots.Single().Pin);
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapAepCompositionReader.ResolveProfileUnitRoots(
            [new(authored)], owner, owner.Digest, [selected with { ContentDigest = new string('a', 71) }]));
        Assert.ThrowsExactly<DeclarativeBootstrapException>(() => BootstrapAepCompositionReader.ResolveProfileUnitRoots(
            [new(authored)], owner, owner.Digest, [selected, selected with { Aep = selected.Aep! with { Version = "8.0.0" } }]));
        Assert.AreEqual(0, composition.Handler.Applications);
    }

    [TestMethod]
    public async Task MixedOriginSelectorsAndAepRegistrationAreRejectedBeforeAnyProviderRead()
    {
        using var fixture = new Fixture(ProfileUnit.None);
        using var composition = new CompositionFixture(fixture);
        var (unit, profile) = await VerifiedPinsAsync(fixture);
        var requests = fixture.Transport.Requests;
        var ambiguousProfile = Select([profile with { LocalProfile = "ambiguous" }], []);
        var ambiguousUnit = Select([], [unit with { LocalInstallationUid = Guid.NewGuid() }]);
        var wrongProvider = Select([], [unit with { Reference = unit.Reference with { Catalog = new("local", "units") } }]);

        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => composition.Service.PreviewAsync(ambiguousProfile, default));
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => composition.Service.PreviewAsync(ambiguousUnit, default));
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => composition.Service.PreviewAsync(wrongProvider, default));
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            composition.Loader.LoadAsync(Select([profile], []).Composition!, Target, default, prepareResources: false));
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            composition.Loader.LoadAsync(Select([], [unit]).Composition!, Target, default, prepareResources: false));

        Assert.AreEqual(requests, fixture.Transport.Requests);
        Assert.AreEqual(0, composition.Handler.Applications);
    }

    [TestMethod]
    public async Task AnExtensionCatalogueCannotSupplyAdministratorEnrollmentPolicies()
    {
        using var fixture = new Fixture(ProfileUnit.AdministratorPolicy);
        var overview = (await fixture.Reader.BrowseAsync(new() { Id = ExtensionId, InstanceId = Instance }, Scope, default))!;
        var release = overview.Catalogues.Catalogues.Single();
        var selection = new AepCatalogueSelection(overview.Installation, release.Namespace, release.Version,
            AepDeclarativeCatalogueProtocol.ReleaseDigest(release));
        var catalogue = fixture.Reader.OpenManifestCatalogue(selection);
        var index = await catalogue.BrowseAsync(default);
        var requests = fixture.Transport.Requests;
        var unit = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => catalogue.GetAsync(index.Pin,
            new(ExtensionKinds.ExtensionEnrollmentPolicy, ResourceNamespace.Default, "extension-controlled", "1.0.0"), default));
        Assert.AreEqual("aep_catalogue_administrator_policy_required", unit.Code);
        Assert.AreEqual(requests, fixture.Transport.Requests);

        var published = release.Profiles.Single();
        var profile = await Assert.ThrowsExactlyAsync<AepProtocolException>(() => fixture.Reader.ReadProfileAsync(selection,
            new(published.Name, published.Version, published.Locale, published.Digest), default));
        Assert.AreEqual("aep_catalogue_administrator_policy_required", profile.Code);
    }

    [TestMethod]
    public async Task AnAepProfileOverTheRemainingBudgetNeverFetchesFiles()
    {
        using var fixture = new Fixture(ProfileUnit.None);
        var (_, profile) = await VerifiedPinsAsync(fixture);
        var requests = fixture.Transport.ContentRequests;

        var failure = await Assert.ThrowsExactlyAsync<AepProtocolException>(() =>
            new BootstrapAepCompositionReader(fixture.Reader).ReadProfileAsync(profile.Aep!, Scope, 1, default));

        Assert.AreEqual("aep_profile_budget_exceeded", failure.Code);
        Assert.AreEqual(requests, fixture.Transport.ContentRequests);
    }

    private static readonly BootstrapApplicationTarget Target = new(
        Guid.Parse("a4cf14b1-f58a-4f3c-a93d-edcb0d48f1b3"), Scope.TargetId);

    private static BootstrapProfileSelection Select(IReadOnlyList<BootstrapPinnedProfile> profiles, IReadOnlyList<BootstrapCatalogUnitPin> units) =>
        new([], Target) { Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, profiles, units) };

    private static async Task<(BootstrapCatalogUnitPin Unit, BootstrapPinnedProfile Profile)> VerifiedPinsAsync(Fixture fixture, string unitName = "unit", string catalogueVersion = "7.0.0")
    {
        var overview = (await fixture.Reader.BrowseAsync(new() { Id = ExtensionId, InstanceId = Instance }, fixture.TargetScope, default))!;
        var release = overview.Catalogues.Catalogues.Single(candidate => candidate.Version == catalogueVersion);
        var digest = AepDeclarativeCatalogueProtocol.ReleaseDigest(release);
        var runtime = new AepCatalogueSelection(overview.Installation, release.Namespace, release.Version, digest);
        var installed = overview.Installation;
        var selected = new BootstrapAepCataloguePin(new(installed.ExtensionId, installed.ExtensionVersion, installed.InstanceId,
            new(installed.RegistrationUid, installed.RegistrationGeneration, installed.RegistrationETag),
            new(installed.EnrollmentUid, installed.EnrollmentGeneration, installed.EnrollmentETag)), release.Namespace, release.Version, digest);
        var catalogue = await fixture.Reader.OpenManifestCatalogue(runtime).BrowseAsync(default);
        var entry = catalogue.Entries.Single(candidate => candidate.Identity.Name == unitName);
        var profile = release.Profiles.Single();
        var native = await fixture.Reader.ReadProfileAsync(runtime, new(profile.Name, profile.Version, profile.Locale, profile.Digest), default);
        return (new(new(catalogue.Pin.Identity, entry.Identity), catalogue.Pin.IndexDigest, entry.ContentDigest, entry.CanonicalDigest) { Aep = selected },
            new(profile.Version, native.Profile.Digest) { Aep = new(selected, profile.Name, profile.Version, profile.Locale, profile.Digest) });
    }

    private sealed class CompositionFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("aep-composition-");
        private readonly string local;
        private readonly string source;
        public BootstrapProfileCatalog Catalog { get; }
        public BootstrapCompositionLoader Loader { get; }
        public DeclarativeBootstrapService Service { get; }
        public CountingHandler Handler { get; } = new();

        public CompositionFixture(Fixture fixture, BootstrapPackCompositionReader? packs = null, BootstrapCompositionDependencyPlanner? dependencies = null)
        {
            local = root.CreateSubdirectory("local").FullName;
            source = root.CreateSubdirectory("source").FullName;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Agentstration:Bootstrap:Path"] = local }).Build();
            Catalog = new(configuration, Mock.Of<IHostEnvironment>());
            var aep = new BootstrapAepCompositionReader(fixture.Reader);
            var catalogue = new BootstrapCompositionCatalogReader(
                new LocalCatalogReader(Mock.Of<IResourceManifestCatalog>(), Mock.Of<IInstallationIdentity>(),
                    Mock.Of<ICurrentRequestContext>(), Mock.Of<IPlatformAuthorizationService>()),
                new SourceResourceManifestCatalog(Mock.Of<ISourceCatalogContentResolver>(), fixture.Manifests),
                new DescendantResourceUseAuthorizer(Mock.Of<IResourceScopeResolver>()), aep);
            Loader = new(Catalog, ReadSourceAsync, catalogue.ReadAsync, new(fixture.Manifests), packs is null ? null : packs.ReadAsync, dependencies, aepReader: aep);
            Service = new(configuration, Catalog, [Handler], NullLogger<DeclarativeBootstrapService>.Instance, compositions: Loader);
        }

        public Task<BootstrapPinnedProfile> AddProfileAsync(string name, string resource, bool source = false) =>
            WriteProfileAsync(name, ResourceManifestSerializer.ToYaml(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind,
                Metadata = new { Name = resource },
                Definition = new { Label = resource }
            }), source);

        public async Task<BootstrapPinnedProfile> WriteProfileAsync(string name, string yaml, bool source = false)
        {
            var directory = Directory.CreateDirectory(Path.Combine(source ? this.source : local, name));
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "entry.yaml"), yaml);
            var profile = await Catalog.LoadFromRootAsync(source ? this.source : local, name, default);
            return new(profile.Summary.Version, profile.Summary.Digest, source ? null : name, source ? SourceRequest(name) : null);
        }

        private async Task<LoadedBootstrapSelection> ReadSourceAsync(BootstrapSourceProfileSelection request, long limit, CancellationToken token)
        {
            Assert.AreEqual(SourceRequest(request.EntryName), request);
            var native = await Catalog.LoadFromRootAsync(source, request.EntryName, token);
            Assert.IsTrue(native.ByteCount <= limit);
            return new([native], new(request.ScopeRef, Guid.Parse("da6f8a73-e660-42c6-816c-c42695806f2f"),
                request.Publisher, request.SourceName, request.SourceVersionUid, "1.0.0", new string('b', 64), request.Channel,
                "revision", request.SnapshotUid, new string('c', 64), SourceCatalogKinds.Bootstrap, request.CatalogName,
                "profiles/catalog.yaml", request.EntryName, request.Locale, request.Path));
        }

        private static BootstrapSourceProfileSelection SourceRequest(string name) =>
            new(ResourceScopeRef.Instance, "fixture", "source", Guid.Parse("b6936b20-c086-44c8-be8c-bb52bd4f7fae"),
                "stable", Guid.Parse("226aad1b-c298-4484-835c-e495d563cbcc"), "profiles", name, "neutral", $"profiles/{name}");

        public void Dispose() => root.Delete(recursive: true);
    }

    private sealed class CountingHandler : IBootstrapResourceHandler
    {
        public string Kind => AepDeclarativeCatalogueReaderTests.Kind;
        public BootstrapProfileScope Scope => BootstrapProfileScope.Workspace;
        public int Plans { get; private set; }
        public int Applications { get; private set; }

        public Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
            BootstrapPlanningContext planning, CancellationToken cancellationToken)
        {
            Plans++;
            return Task.FromResult(new BootstrapResourcePlanResult(BootstrapResourceDisposition.Create));
        }

        public Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
            CancellationToken cancellationToken)
        {
            Applications++;
            return Task.FromResult(BootstrapResourceApplyResult.Created);
        }
    }

    private enum ProfileUnit { None, SameRelease, WrongCatalogue, Foreign, AdministratorPolicy }

    private sealed class Fixture : IDisposable
    {
        private static readonly Guid RegistrationUid = Guid.Parse("07546627-164a-43e4-8aba-4a675704bfdc");
        private static readonly Guid EnrollmentUid = Guid.Parse("351ca0cc-adb4-4604-ad51-e0b1514e6f4a");
        public ResourceScopeRef TargetScope { get; }
        public CatalogueTransport Transport { get; }
        public ResourceManifestCatalogReader Manifests { get; }
        public AepDeclarativeCatalogueReader Reader { get; }
        public ExtensionRegistrationResource Registration { get; set; }
        public string RegistrationRevision { get; set; } = "registration";
        public string? Unlisted { get; set; }

        public Fixture(ProfileUnit profileUnit = ProfileUnit.Foreign, IResourceManifestDefinitionValidator? unitValidator = null,
            object? unitDefinition = null, bool managed = false, AepStorageTypeContribution? runtimeStorage = null, bool splitTypeReleases = false,
            ResourceScopeRef? targetScope = null)
        {
            var scope = targetScope ?? Scope;
            TargetScope = scope;
            Manifests = new([unitValidator ?? new NativeValidator()]);
            Transport = new(profileUnit, unitValidator?.Kind ?? Kind, unitDefinition ?? new { Label = "native content" }, managed, splitTypeReleases)
            { RuntimeStorageTypes = runtimeStorage is null ? [] : [runtimeStorage] };
            var store = new Mock<IResourceStore>(MockBehavior.Strict);
            Registration = new ExtensionRegistrationResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ExtensionKinds.ExtensionRegistration,
                Uid = RegistrationUid,
                Generation = 2,
                ScopeRef = scope,
                Metadata = new() { Name = "fixture" },
                Definition = new()
                {
                    DisplayName = "Fixture",
                    Endpoint = Endpoint,
                    ExpectedExtensionId = ExtensionId,
                    AuthenticationMode = AepTransportAuthenticationMode.StaticBearer,
                    EnrollmentMode = AepEnrollmentMode.SharedKeyFile,
                    Credential = new("fixture-credential", scope, ResourceNamespace.Default)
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
                    TargetScopeRef = scope,
                    RegistrationName = Registration.Name,
                    EnrollmentMode = AepEnrollmentMode.SharedKeyFile,
                    State = AepEnrollmentState.Available
                }
            };
            store.Setup(value => value.ListVisibleAsync<ExtensionRegistrationResource>(scope, ExtensionKinds.ExtensionRegistration,
                    0, 1000, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => [new(Registration, RegistrationRevision, DateTimeOffset.UnixEpoch)]);
            store.Setup(value => value.ListExactAsync<AepEnrollmentRequestResource>(ResourceScopeRef.Instance, ExtensionKinds.AepEnrollmentRequest,
                    0, 1000, It.IsAny<CancellationToken>()))
                .ReturnsAsync([new(enrollment, "enrollment", DateTimeOffset.UnixEpoch)]);
            var scopes = new Mock<IResourceScopeOperations>(MockBehavior.Strict);
            Authorize<AepCatalogueOverview?>(scopes);
            Authorize<BootstrapAepSelectionCatalogue>(scopes);
            Authorize<ResourceManifestCatalogIndex>(scopes);
            Authorize<CatalogResourceManifest>(scopes);
            Authorize<(ExtensionRegistrationResource, AepManifest?)>(scopes);
            Authorize<(AepCatalogueProfile, LoadedBootstrapProfile, string?)>(scopes);
            var factory = new Mock<IHttpClientFactory>(MockBehavior.Strict);
            factory.Setup(value => value.CreateClient(AepDeclarativeCatalogueReader.HttpClientName)).Returns(() => new HttpClient(Transport, false));
            var secrets = new Mock<ISecretResolver>(MockBehavior.Strict);
            secrets.Setup(value => value.ResolveAsync(It.IsAny<SecretReference>(), It.IsAny<SecretResolutionContext>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new ResolvedSecret(new(ResourceNamespace.Default, "Secret", "fixture-credential"),
                    new(ResourceNamespace.Default, "Vault", "fixture-vault"), new("synthetic authentication fixture"u8)));
            var lifecycle = new Mock<IResourceLifecycleStore>(MockBehavior.Strict);
            lifecycle.Setup(value => value.FindUnlistedAsync(It.IsAny<IReadOnlyCollection<Guid>>(), default)).ReturnsAsync(
                (IReadOnlyCollection<Guid> candidates, CancellationToken _) => candidates.Where(candidate =>
                    candidate == RegistrationUid && Unlisted == "registration"
                    || candidate == EnrollmentUid && Unlisted == "enrollment").ToHashSet());
            Reader = new(new(store.Object, []), scopes.Object, factory.Object, secrets.Object, new(), Manifests, lifecycle: lifecycle.Object);
        }

        private void Authorize<T>(Mock<IResourceScopeOperations> scopes) => scopes.Setup(value => value.WriteAsync(
                ExtensionKinds.ExtensionRegistration, TargetScope, AuthorizationPermissions.ResourcesRead,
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
        public bool Available { get; set; } = true;

        public IReadOnlyList<AepStorageTypeContribution> RuntimeStorageTypes { get; set; } = [];

        public CatalogueTransport(ProfileUnit profileUnit, string unitKind, object unitDefinition, bool managed, bool splitTypeReleases)
        {
            var unitNamespace = managed ? ResourceNamespace.Parse(ExtensionId) : ResourceNamespace.Default;
            var (entry, unitPin) = AddUnit("unit");
            var indexPin = AddIndex("catalog.json", entry);
            var profileRoot = "profiles/choice/2.0.0/neutral";
            var canonical = entry.CanonicalDigest;
            var catalogueName = profileUnit == ProfileUnit.WrongCatalogue ? "outside" : "units";
            BootstrapProfileUnitRoot[] unitRoots = profileUnit switch
            {
                ProfileUnit.SameRelease or ProfileUnit.WrongCatalogue => [new(new(new(new($"aep.{ExtensionId}", catalogueName), new(unitKind, unitNamespace, "unit", "1.0.0")),
                    indexPin.Digest, unitPin.Digest, canonical))],
                ProfileUnit.Foreign => [new(new(new(new("aep.extension.other", "foreign"), new(Kind, ResourceNamespace.Default, "independent", "1.0.0")),
                    indexPin.Digest, unitPin.Digest, canonical))],
                _ => []
            };
            var descriptor = JsonSerializer.SerializeToUtf8Bytes(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = "BootstrapProfile",
                Metadata = new { Name = "choice" },
                Definition = new { Version = "2.0.0", UnitRoots = unitRoots }
            }, Json);
            var profileResource = profileUnit == ProfileUnit.AdministratorPolicy
                ? "{\"apiVersion\":\"agentstration.io/v1\",\"kind\":\"ExtensionEnrollmentPolicy\",\"metadata\":{\"name\":\"extension-controlled\"},\"definition\":{\"extensionId\":\"extension.catalogue\"}}"u8.ToArray()
                : "{\"apiVersion\":\"agentstration.io/v1\",\"kind\":\"FixtureResource\",\"metadata\":{\"name\":\"profile-entry\"},\"definition\":{\"label\":\"root\"}}"u8.ToArray();
            AepCatalogueFilePin[] profileFiles =
            [
                Add("profile.yaml", descriptor, profileRoot),
                Add("resources.yaml", profileResource, profileRoot)
            ];
            AepCatalogueProfilePin[] profiles =
                [new("choice", "2.0.0", "neutral", profileRoot, AepDeclarativeCatalogueProtocol.ProfileDigest(profileFiles), profileFiles)];
            AepDeclarativeCatalogueRelease[] releases = [new("units", "7.0.0", indexPin, [indexPin, unitPin], profiles)];
            if (splitTypeReleases)
            {
                var (successor, successorPin) = AddUnit("successor");
                var nextIndex = AddIndex("successor-catalog.json", successor);
                releases = [.. releases, new("units", "8.0.0", nextIndex, [nextIndex, successorPin], profiles)];
            }
            inventory = new(ExtensionId, "4.0.0", releases);

            AepCatalogueFilePin AddIndex(string path, ResourceManifestCatalogEntry entry) => Add(path, JsonSerializer.SerializeToUtf8Bytes(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = ResourceManifestCatalogContract.Kind,
                Metadata = new { Name = "units" },
                Definition = new { Entries = new[] { entry } }
            }, Json));

            (ResourceManifestCatalogEntry Entry, AepCatalogueFilePin File) AddUnit(string name)
            {
                var unit = JsonSerializer.SerializeToElement(new
                {
                    ApiVersion = ResourceApiVersions.CoreV1,
                    Kind = unitKind,
                    Metadata = new { Name = name, Namespace = unitNamespace },
                    Definition = unitDefinition
                }, Json);
                var path = $"{name}.json";
                var raw = Encoding.UTF8.GetBytes(unit.GetRawText());
                return (new()
                {
                    Identity = new(unitKind, unitNamespace, name, "1.0.0"),
                    Path = path,
                    ContentDigest = ResourceManifestCatalogReader.Digest(raw),
                    CanonicalDigest = ResourceManifestCatalogReader.CanonicalDigest(unit),
                    ManagementIntent = managed ? ResourceManifestManagementIntent.ExtensionManaged : ResourceManifestManagementIntent.Editable
                }, Add(path, raw));
            }
        }

        private AepCatalogueFilePin Add(string path, byte[] bytes, string? root = null)
        {
            files.Add(root is null ? path : $"{root}/{path}", bytes);
            return new(path, bytes.Length, AepDeclarativeCatalogueProtocol.Digest(bytes));
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.AreEqual("Bearer", request.Headers.Authorization?.Scheme);
            Requests++;
            if (!Available) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            HttpContent content;
            switch (request.RequestUri!.AbsolutePath)
            {
                case AepProtocol.DiscoveryPath:
                    var capabilities = new Dictionary<string, AepCapabilityDescriptor>
                    { [AepDeclarativeCatalogueProtocol.Capability] = new(AepDeclarativeCatalogueProtocol.Version, AepDeclarativeCatalogueProtocol.Path) };
                    var contributions = new AepContributions([]);
                    if (RuntimeStorageTypes.Count > 0)
                    {
                        capabilities.Add(AepStorageProtocol.Capability, new(AepStorageProtocol.Version, AepStorageProtocol.BindingPath));
                        contributions = contributions with { StorageTypes = RuntimeStorageTypes };
                    }
                    content = JsonContent.Create(new AepManifest(AepProtocol.Version, new(ExtensionId, "Fixture", "4.0.0"),
                        capabilities, contributions), options: AepProtocol.JsonOptions);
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
