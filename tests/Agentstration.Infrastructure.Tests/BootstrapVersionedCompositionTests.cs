using System.Text;
using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Identity;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Sources.Contracts;
using Agentstration.Web.Hosting;
using Agentstration.Work.Storage.Abstractions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class BootstrapVersionedCompositionTests
{
    private const string Kind = "CompositionExample";
    private static readonly BootstrapApplicationTarget Target = new(
        Guid.Parse("da6f8a73-e660-42c6-816c-c42695806f2f"), Guid.Parse("f38e3474-3c33-4437-8203-c4768426aa89"));
    private static readonly Guid Installation = Guid.Parse("63a5626c-fb02-4c72-a97e-fa2aaac4ae98");
    private static readonly Guid SourceUid = Guid.Parse("ad00ea63-8904-41da-a598-60399c407507");
    private static readonly Guid SourceVersion = Guid.Parse("b6936b20-c086-44c8-be8c-bb52bd4f7fae");
    private static readonly Guid Snapshot = Guid.Parse("226aad1b-c298-4484-835c-e495d563cbcc");
    private static readonly string SnapshotDigest = new('a', 64);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task LegacyPreviewRequiresTheExactSelectedProfileRevision()
    {
        using var fixture = new Fixture();
        var directory = fixture.WriteProfile("selected", [], ["original"]);
        var pin = await fixture.PinAsync("selected");
        var selection = new BootstrapProfileSelection(["selected"], Target)
        { ExpectedProfiles = [new("selected", pin.Version, pin.Digest)] };
        var preview = await fixture.Service.PreviewAsync(selection, default);
        Assert.AreEqual("original", preview.Resources.Single().Name);

        await File.WriteAllTextAsync(Path.Combine(directory, "10.yaml"), Fixture.Inline("changed"));

        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => fixture.Service.ExecuteAsync(selection, default,
            expectedDigest: preview.Digest));
        Assert.AreEqual("bootstrap_profile_revision_changed", failure.Message);
        Assert.AreEqual(0, fixture.Handler.Applications);
        Assert.HasCount(1, fixture.Handler.Planned);
    }

    [TestMethod]
    public async Task NativePreviewComposesOrderedLocalAndSourceProfilesAndDeduplicatesTheirSharedUnit()
    {
        using var fixture = new Fixture();
        var unit = fixture.AddUnit("1.2.0", source: true);
        fixture.WriteProfile("local-first", [new(unit, [Choice("profile override")])], ["alpha", "bravo"]);
        fixture.WriteProfile("source-second", [new(unit)], ["charlie"], source: true);
        var local = await fixture.PinAsync("local-first");
        var source = await fixture.PinAsync("source-second", source: true);
        var selection = Selection([local, source], [unit]);

        var preview = await fixture.Service.PreviewAsync(selection, default);
        var repeated = await fixture.Service.PreviewAsync(selection, default);

        CollectionAssert.AreEqual(new[] { "local-first", "source-second" }, preview.Profiles.Select(profile => profile.Name).ToArray());
        CollectionAssert.AreEqual(new[] { "alpha", "bravo", "shared", "charlie" }, preview.Resources.Select(resource => resource.Name).ToArray());
        Assert.AreEqual(preview.Digest, repeated.Digest);
        Assert.AreEqual(2, fixture.Reads);
        var evidence = preview.Composition!;
        Assert.AreEqual(source.Digest, evidence.Profiles[1].ContentDigest);
        Assert.AreEqual(Snapshot, evidence.Profiles[1].Source!.SnapshotUid);
        Assert.AreEqual(unit.Reference, evidence.Roots[2].Catalog!.Reference);
        Assert.AreEqual(SnapshotDigest, evidence.Roots[2].Source!.SnapshotDigest);
        Assert.AreEqual("profile override", fixture.Handler.Planned[2].Definition.GetProperty("label").GetString());
        Assert.AreEqual(0, fixture.Handler.Applications);
    }

    [TestMethod]
    public async Task DirectUnitRootsUseOperatorSelectionsAndKeepExecutionOutOfTheCompositionPath()
    {
        using var fixture = new Fixture();
        var pin = fixture.AddUnit("1.0.0");
        var selected = Selection([], [pin], [new(pin, [Choice("operator")])]);

        var preview = await fixture.Service.PreviewAsync(selected, default);
        var execution = await fixture.Service.ExecuteAsync(selected, default);

        Assert.AreEqual(0, preview.Profiles.Count);
        Assert.AreEqual("shared", preview.Resources.Single().Name);
        Assert.AreEqual(Installation, preview.Composition!.Roots.Single().Catalog!.LocalInstallationUid);
        Assert.AreEqual("operator", fixture.Handler.Planned[0].Definition.GetProperty("label").GetString());
        Assert.IsNotNull(execution.Error);
        Assert.AreEqual(0, fixture.Handler.Applications);
    }

    [TestMethod]
    public async Task CompositionRejectsPeerOverridesBeforeCatalogReads()
    {
        using var fixture = new Fixture();
        var unit = fixture.AddUnit("1.0.0");
        fixture.WriteProfile("one", [new(unit, [Choice("first")])], []);
        fixture.WriteProfile("two", [new(unit, [Choice("second")])], []);
        var selection = Selection([await fixture.PinAsync("one"), await fixture.PinAsync("two")], []);

        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => fixture.Service.PreviewAsync(selection, default));

        Assert.Contains("disagree", failure.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, fixture.Reads);
    }

    [TestMethod]
    public async Task OnlyTheActiveInfrastructureVariantReadsItsConditionalUnit()
    {
        using var fixture = new Fixture();
        var ollama = fixture.AddUnit("1.0.0");
        var foundry = fixture.AddUnit("2.0.0", source: true);
        fixture.WriteVariantProfile("choice", ollama, foundry);
        var pin = await fixture.PinAsync("choice");
        var fixedChoice = Selection([pin], []);
        await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => fixture.Service.PreviewAsync(fixedChoice, default));
        Assert.AreEqual(0, fixture.Reads);

        var explicitChoice = Selection([pin with { Variant = "foundry" }], []) with { Variant = "ollama" };
        var preview = await fixture.Service.PreviewAsync(explicitChoice, default);
        Assert.AreEqual("ollama", preview.ActiveVariant);
        CollectionAssert.AreEqual(new[] { "fixed", "ollama", "shared" }, preview.Resources.Select(resource => resource.Name).ToArray());
        Assert.AreEqual(ollama, preview.Composition!.Roots.Last().Catalog);
        Assert.AreEqual(1, fixture.Reads);

        var overrideOnly = await fixture.Service.PreviewAsync(Selection([pin with { Variant = "foundry" }], []), default);
        Assert.AreEqual("foundry", overrideOnly.ActiveVariant);
        Assert.AreEqual(foundry, overrideOnly.Composition!.Roots.Last().Catalog);
        Assert.AreEqual(2, fixture.Reads);
        Assert.AreNotEqual(preview.Digest, overrideOnly.Digest);
    }

    [TestMethod]
    public async Task ConflictingInfrastructureOverridesFailBeforeCatalogReads()
    {
        using var fixture = new Fixture();
        var ollama = fixture.AddUnit("1.0.0");
        var foundry = fixture.AddUnit("2.0.0");
        fixture.WriteVariantProfile("one", ollama, foundry);
        fixture.WriteVariantProfile("two", ollama, foundry);
        var selection = Selection([(await fixture.PinAsync("one")) with { Variant = "ollama" },
            (await fixture.PinAsync("two")) with { Variant = "foundry" }], []);

        var exception = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => fixture.Service.PreviewAsync(selection, default));

        Assert.Contains("conflicting infrastructure variants", exception.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, fixture.Reads);
    }

    [TestMethod]
    public async Task MutuallyExclusiveFilesCanSupplyOneNativeAddressButCommonOverlapIsRejected()
    {
        using var fixture = new Fixture();
        var path = fixture.WriteVariantProfile("choice", fixture.AddUnit("1.0.0"), fixture.AddUnit("2.0.0"));
        File.WriteAllText(Path.Combine(path, "20.yaml"), Fixture.Inline("stable-model-role"));
        File.WriteAllText(Path.Combine(path, "30.yaml"), Fixture.Inline("stable-model-role"));
        var pin = await fixture.PinAsync("choice");

        var ollama = await fixture.Service.PreviewAsync(Selection([pin], []) with { Variant = "ollama" }, default);
        var foundry = await fixture.Service.PreviewAsync(Selection([pin], []) with { Variant = "foundry" }, default);
        Assert.HasCount(1, ollama.Resources.Where(resource => resource.Name == "stable-model-role"));
        Assert.HasCount(1, foundry.Resources.Where(resource => resource.Name == "stable-model-role"));

        File.WriteAllText(Path.Combine(path, "10.yaml"), Fixture.Inline("stable-model-role"));
        var overlap = Selection([await fixture.PinAsync("choice")], []) with { Variant = "ollama" };
        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => fixture.Service.PreviewAsync(overlap, default));

        Assert.Contains("incompatible declarations", failure.Message, StringComparison.Ordinal);
        Assert.AreEqual(2, fixture.Reads);
    }

    [TestMethod]
    public async Task TheSameNativeAddressCannotSelectIncompatibleCatalogVersions()
    {
        using var fixture = new Fixture();
        var selection = Selection([], [fixture.AddUnit("1.0.0"), fixture.AddUnit("2.0.0")]);

        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => fixture.Service.PreviewAsync(selection, default));

        Assert.Contains("incompatible declarations", failure.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, fixture.Handler.Planned.Count);
    }

    [TestMethod]
    public async Task DescriptorlessProfileKeepsFileAndDocumentOrderAndPinsAnInertAttachment()
    {
        using var fixture = new Fixture();
        var path = fixture.WriteProfile("pinned", [], ["alpha", "bravo"]);
        File.Delete(Path.Combine(path, "profile.yaml"));
        File.WriteAllText(Path.Combine(path, "00.yaml"), Fixture.Inline("first"));
        File.WriteAllText(Path.Combine(path, "readme.txt"), "first");
        var pin = await fixture.PinAsync("pinned");
        var selection = Selection([pin], []);
        var initial = await fixture.Service.PreviewAsync(selection, default);
        CollectionAssert.AreEqual(new[] { "first", "alpha", "bravo" }, initial.Resources.Select(resource => resource.Name).ToArray());
        Assert.AreEqual("1.0.0", initial.Profiles.Single().Version);

        File.WriteAllText(Path.Combine(path, "readme.txt"), "second");
        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => fixture.Service.PreviewAsync(selection, default));

        Assert.Contains("immutable version and digest", failure.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task VersionRegistrationRetainsTheProfileAndRejectsReplacingItsContent()
    {
        using var fixture = new Fixture();
        var unit = fixture.AddUnit("1.0.0");
        var path = fixture.WriteProfile("registered", [new(unit)], ["alpha"]);
        var first = Selection([await fixture.PinAsync("registered")], []);

        _ = await fixture.Service.PreviewAsync(first, default);
        Assert.AreEqual(0, fixture.Store.Writes);
        var registered = (await fixture.Service.RegisterCompositionAsync(first, default)).Single();
        var repeated = (await fixture.Service.RegisterCompositionAsync(first, default)).Single();
        Assert.AreEqual(registered, repeated);
        var retained = (await fixture.History.ListVersionsAsync(registered.ProfileId, default)).Single();
        Assert.AreEqual(unit, retained.Composition!.UnitRoots.Single().Pin);
        Assert.AreEqual(2, fixture.Store.Writes);

        File.WriteAllText(Path.Combine(path, "attachment.txt"), "changed");
        var candidate = Selection([await fixture.PinAsync("registered")], []);
        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() =>
            fixture.Service.RegisterCompositionAsync(candidate, default));
        Assert.Contains("already has different content", failure.Message, StringComparison.Ordinal);
        Assert.AreEqual(2, fixture.Store.Writes);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CumulativeCompositionBudgetsAreBounded(bool bytes)
    {
        using var fixture = new Fixture();
        foreach (var name in new[] { "one", "two" })
        {
            var count = bytes ? 1 : 257;
            var path = fixture.WriteProfile(name, [], Enumerable.Range(0, count).Select(index => $"{name}-{index}").ToArray());
            if (bytes)
            {
                using var attachment = File.Create(Path.Combine(path, "attachment.txt"));
                attachment.SetLength(17 * 1024 * 1024);
            }
        }
        var selection = Selection([await fixture.PinAsync("one"), await fixture.PinAsync("two")], []);

        var failure = await Assert.ThrowsExactlyAsync<DeclarativeBootstrapException>(() => fixture.Service.PreviewAsync(selection, default));

        Assert.Contains(bytes ? "Bootstrap profile 'two' exceeds" : "512 resource declarations", failure.Message, StringComparison.Ordinal);
        Assert.AreEqual(0, fixture.Handler.Planned.Count);
    }

    private static ResourceManifestBindingSelection Choice(string value) => new("label", new(JsonSerializer.SerializeToElement(value)));

    private static BootstrapProfileSelection Selection(IReadOnlyList<BootstrapPinnedProfile> profiles,
        IReadOnlyList<BootstrapCatalogUnitPin> units, IReadOnlyList<BootstrapUnitBindingSelections>? bindings = null) =>
        new([], Target) { Composition = new(BootstrapCompositionContract.Format, BootstrapProfileScope.Workspace, profiles, units, bindings) };

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("bootstrap-composition-");
        private readonly string local;
        private readonly string source;
        private readonly BootstrapProfileCatalog catalog;
        private readonly ResourceManifestCatalogReader manifests = new([new FamilyValidator()]);
        private readonly Dictionary<BootstrapCatalogUnitPin, BootstrapLoadedUnit> units = [];
        public RecordingHandler Handler { get; } = new();
        public DeclarativeBootstrapService Service { get; }
        public BootstrapVersionHistory History { get; }
        public MemoryResourceStore Store { get; }
        public int Reads { get; private set; }

        public Fixture()
        {
            local = root.CreateSubdirectory("local").FullName;
            source = root.CreateSubdirectory("source").FullName;
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Agentstration:Bootstrap:Path"] = local }).Build();
            var environment = new Mock<IHostEnvironment>();
            environment.SetupGet(host => host.ContentRootPath).Returns(root.FullName);
            catalog = new(configuration, environment.Object);
            var loader = new BootstrapCompositionLoader(catalog, LoadSourceAsync, LoadUnitAsync, new(manifests));
            var context = new CurrentRequestContext();
            Store = new(context);
            History = new(Store, context, catalog, new EphemeralDataProtectionProvider(), TimeProvider.System,
                new(), Mock.Of<IResourceScopeResolver>(), Mock.Of<IResourceIdentityCatalog>(), Mock.Of<IWorkplaceRepository>());
            Service = new(configuration, catalog, [Handler], NullLogger<DeclarativeBootstrapService>.Instance,
                versionHistory: History, compositions: loader);
        }

        public string WriteProfile(string name, IReadOnlyList<BootstrapProfileUnitRoot> unitRoots,
            IReadOnlyList<string> inline, bool source = false)
        {
            var directory = Directory.CreateDirectory(Path.Combine(source ? this.source : local, name));
            File.WriteAllText(Path.Combine(directory.FullName, "profile.yaml"), ResourceManifestSerializer.ToYaml(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = "BootstrapProfile",
                Metadata = new { Name = name },
                Definition = new { Version = "1.0.0", UnitRoots = unitRoots }
            }));
            if (inline.Count > 0) File.WriteAllText(Path.Combine(directory.FullName, "10.yaml"), string.Join("\n---\n", inline.Select(Inline)));
            return directory.FullName;
        }

        public string WriteVariantProfile(string name, BootstrapCatalogUnitPin ollama, BootstrapCatalogUnitPin foundry)
        {
            var directory = WriteProfile(name, [], ["fixed"]);
            File.WriteAllText(Path.Combine(directory, "profile.yaml"), ResourceManifestSerializer.ToYaml(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = "BootstrapProfile",
                Metadata = new { Name = name },
                Definition = new
                {
                    Version = "1.0.0",
                    Infrastructure = new BootstrapInfrastructureChoice([
                        new("ollama", ["20.yaml"], [], [new(ollama)]),
                        new("foundry", ["30.yaml"], [], [new(foundry)])])
                }
            }));
            File.WriteAllText(Path.Combine(directory, "20.yaml"), Inline("ollama"));
            File.WriteAllText(Path.Combine(directory, "30.yaml"), Inline("foundry"));
            return directory;
        }

        public static string Inline(string name) => ResourceManifestSerializer.ToYaml(new
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind,
            Metadata = new { Name = name },
            Definition = new { Label = name }
        });

        public async Task<BootstrapPinnedProfile> PinAsync(string name, bool source = false)
        {
            var loaded = await catalog.LoadFromRootAsync(source ? this.source : local, name, default);
            return new(loaded.Summary.Version, loaded.Summary.Digest, source ? null : name, source ? SourceRequest(name) : null);
        }

        public BootstrapCatalogUnitPin AddUnit(string version, bool source = false)
        {
            var document = JsonSerializer.SerializeToElement(new
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind,
                Metadata = new { Name = "shared" },
                Bindings = new[] { new ResourceManifestBindingSlot
                {
                    Name = "label", Kind = ResourceManifestBindingKind.Text, Default = new(JsonSerializer.SerializeToElement("immutable"))
                } },
                Definition = new { Label = new { Binding = "label" } }
            }, Json);
            var raw = Encoding.UTF8.GetBytes(document.GetRawText());
            var reference = new ResourceCatalogReference(new(source ? "source.fixture.distribution" : "local", "units"),
                new(Kind, ResourceNamespace.Default, "shared", version));
            var index = ResourceManifestCatalogReader.Digest("index"u8);
            var pin = new BootstrapCatalogUnitPin(reference, index, ResourceManifestCatalogReader.Digest(raw),
                ResourceManifestCatalogReader.CanonicalDigest(document), source ? null : Installation, source
                    ? new(new(ResourceScopeRef.Instance, "fixture", "distribution", SourceVersion, "stable", Snapshot,
                        SourceCatalogKinds.ResourceManifest, "units"), SourceUid, SnapshotDigest)
                    : null);
            units.Add(pin, new(manifests.ReadManifest(new(reference.Catalog, index), new()
            {
                Identity = reference.Manifest,
                Path = "shared.json",
                ContentDigest = pin.ContentDigest,
                CanonicalDigest = pin.CanonicalDigest
            }, raw), source
                ? new(SourceUid, SourceVersion, "3.0.0", "stable", Snapshot, SnapshotDigest, SourceCatalogKinds.ResourceManifest, "units", "units/catalog.yaml")
                : null));
            return pin;
        }

        private async Task<LoadedBootstrapSelection> LoadSourceAsync(
            BootstrapSourceProfileSelection selection, long maximumBytes, CancellationToken token)
        {
            Assert.AreEqual(SourceRequest(selection.EntryName), selection);
            var loaded = await catalog.LoadFromRootAsync(source, selection.EntryName, token);
            Assert.IsTrue(loaded.ByteCount <= maximumBytes);
            return new([loaded], new(selection.ScopeRef, SourceUid, selection.Publisher, selection.SourceName, SourceVersion,
                "3.0.0", SnapshotDigest, selection.Channel, "revision", Snapshot, SnapshotDigest, SourceCatalogKinds.Bootstrap,
                selection.CatalogName, "profiles/catalog.yaml", selection.EntryName, selection.Locale, selection.Path));
        }

        private Task<BootstrapLoadedUnit> LoadUnitAsync(BootstrapCatalogUnitPin pin, ResourceScopeRef target, CancellationToken token)
        {
            Assert.AreEqual(ResourceScopeRef.Workspace(Target.WorkspaceId!.Value), target);
            Reads++;
            return Task.FromResult(units[pin]);
        }

        private static BootstrapSourceProfileSelection SourceRequest(string name) =>
            new(ResourceScopeRef.Instance, "fixture", "distribution", SourceVersion, "stable", Snapshot,
                "profiles", name, "neutral", $"profiles/{name}");

        public void Dispose() => root.Delete(recursive: true);
    }

    private sealed class FamilyValidator : IResourceManifestBindingTemplateValidator
    {
        public string Kind => BootstrapVersionedCompositionTests.Kind;
        public IReadOnlyList<ResourceManifestDefinitionIssue> Validate(JsonElement definition) =>
            definition.GetProperty("label").ValueKind == JsonValueKind.String ? [] : [new("label_invalid", "A native label is required.")];
        public IReadOnlyList<ResourceManifestDefinitionIssue> ValidateTemplate(
            JsonElement definition, IReadOnlyList<ResourceManifestBindingUse> bindings) =>
            bindings is [{ Path: "/label" }] ? [] : [new("label_invalid", "The template may bind its native label.")];
    }

    private sealed class RecordingHandler : IBootstrapResourceHandler
    {
        public string Kind => BootstrapVersionedCompositionTests.Kind;
        public BootstrapProfileScope Scope => BootstrapProfileScope.Workspace;
        public List<BootstrapResourceDocument> Planned { get; } = [];
        public int Applications { get; private set; }

        public Task<BootstrapResourcePlanResult> PlanAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
            BootstrapPlanningContext planning, CancellationToken cancellationToken)
        {
            Planned.Add(resource);
            return Task.FromResult(new BootstrapResourcePlanResult(BootstrapResourceDisposition.Create));
        }

        public Task<BootstrapResourceApplyResult> ApplyAsync(BootstrapResourceDocument resource, BootstrapResourceOperationContext operation,
            CancellationToken cancellationToken)
        {
            Applications++;
            return Task.FromResult(BootstrapResourceApplyResult.Created);
        }
    }
}
