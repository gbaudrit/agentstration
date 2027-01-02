using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Asc.Abstractions;
using Agentstration.Bootstrap.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Packs;
using Agentstration.Infrastructure.Storage;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Storage.Contracts;
using Agentstration.Stores;
using Agentstration.Web.Hosting;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class NantesPackQualificationTests
{
    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;
    private static readonly PackIdentity Identity = new("agentstration", "nantes");
    private const string MainRelease = "1.0.1";
    private const string UpgradeRelease = "1.0.2";
    private const string DraftChainRelease = "1.0.3";
    private const string MarkerVersion = "1.0.0";
    private const string UpgradeMarkerVersion = "1.0.1";
    private const string DraftChainMarkerVersion = "1.0.2";
    private const string UpgradeModelProfileName = "nantes-qualification-upgrade-check";
    private const string UpgradeModelConfiguration = "Agentstration:Bootstrap:Parameters:NantesQualificationUpgradeModel";
    private const string MainRoot = "profiles/nantes/";
    private const string SecondRoot = "profiles/qualification-marker/";

    [TestMethod]
    public async Task OneVerifiedNantesArchiveContainsTheSameBusinessRootsForBothWorkspaceVariants()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "NantesPack", "rss-2-0-complete");
        await using var shipped = File.OpenRead(Path.Combine(directory, "nantes.pack.zip"));
        var canonical = await new ZipPackArchiveReader().ReadAsync(shipped, "nantes.pack.zip", TestContext.CancellationToken);
        var profile = canonical.ProfileContents.Single();
        Assert.AreEqual("2.0.1", profile.Pin.Identity.Version);
        var definition = profile.Descriptor!.Value.GetProperty("definition");
        var infrastructure = definition.GetProperty("infrastructure").Deserialize<BootstrapInfrastructureChoice>(Json)!;
        var ollama = infrastructure.Variants.Single(variant => variant.Name == "ollama").ResourceFiles.ToArray();
        var foundry = infrastructure.Variants.Single(variant => variant.Name == "foundry").ResourceFiles.ToArray();
        var common = profile.Resources.Where(resource => !ollama.Contains(resource.Path) && !foundry.Contains(resource.Path))
            .Select(resource => resource.Path).ToArray();
        Assert.HasCount(31, common);
        var fileMap = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var resource in profile.Resources)
        {
            var provider = ollama.Contains(resource.Path) ? "bootstrap-ollama" : foundry.Contains(resource.Path) ? "foundry" : null;
            if (provider is null)
            {
                fileMap.Add(resource.Path, Serialize(resource.Manifest));
                continue;
            }
            // The retained maintenance fixtures exercise fixed-provider profiles.
            var manifestNode = JsonNode.Parse(resource.Manifest.GetRawText())!.AsObject();
            manifestNode["definition"]!["provider"] = JsonSerializer.SerializeToNode(
                new { name = provider, scopeRef = ResourceScopeRef.Instance.Value, @namespace = "default" }, Json);
            fileMap.Add(resource.Path, Serialize(manifestNode));
        }
        var fixedInfrastructure = infrastructure with
        {
            Variants = infrastructure.Variants.Select(variant => variant with { ProviderContributionId = null }).ToArray()
        };
        fileMap.Add(MainRoot + "profile.json", Serialize(Manifest("nantes", "Nantes", MainRelease, fixedInfrastructure)));
        fileMap.Add(SecondRoot + "profile.json", Serialize(Manifest("qualification-marker", "Nantes qualification marker", MarkerVersion, null)));
        fileMap.Add(SecondRoot + "marker.json", Serialize(new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "Schema",
            Metadata = new() { Namespace = Identity.Namespace, Name = "nantes-qualification-marker" },
            Definition = JsonSerializer.SerializeToElement(new
            {
                displayName = "Nantes qualification marker",
                format = "json-schema",
                dialect = "https://json-schema.org/draft/2020-12/schema",
                version = "1.0.0",
                content = new { type = "object" }
            }, Json)
        }));
        var manifest = new PackManifest
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = PackKinds.Pack,
            Metadata = new()
            {
                Name = Identity.Name,
                Publisher = Identity.Publisher,
                Version = MainRelease,
                Purpose = PackPurpose.Sample,
                DisplayName = "Nantes"
            },
            Definition = new()
            {
                TargetScope = ResourceScopeKind.Workspace,
                Profiles = [
                    Entry("nantes", MainRelease, MainRoot, [.. common, .. ollama, .. foundry]),
                    Entry("qualification-marker", MarkerVersion, SecondRoot, [SecondRoot + "marker.json"])
                ]
            }
        };
        fileMap.Add("pack.json", Serialize(manifest));

        await using var zip = Archive(fileMap);
        await using var repeated = Archive(fileMap);
        CollectionAssert.AreEqual(zip.ToArray(), repeated.ToArray());
        var token = TestContext.CancellationToken;
        var archive = await new ZipPackArchiveReader().ReadAsync(zip, $"nantes-{MainRelease}.pack.zip", token);
        var index = archive.ProfileIndex!;
        Assert.AreEqual(Identity, index.Identity);
        Assert.AreEqual(MainRelease, index.Version);
        Assert.HasCount(2, index.Profiles);
        var main = index.Profiles.Single(profile => profile.Identity.Name == "nantes");
        var second = index.Profiles.Single(profile => profile.Identity.Name == "qualification-marker");
        Assert.AreEqual(MainRelease, main.Identity.Version);
        Assert.AreEqual(MarkerVersion, second.Identity.Version);
        Assert.HasCount(35, main.Resources);
        Assert.HasCount(33, main.Resources.Select(resource => resource.Identity).Distinct().ToArray());
        Assert.AreEqual("nantes-qualification-marker", second.Resources.Single().Identity.Name);
        Assert.IsTrue(main.Resources.All(resource => resource.Identity.Namespace == Identity.Namespace));
        var stored = fileMap.Where(item => item.Key.StartsWith(MainRoot + "common/", StringComparison.Ordinal))
            .Select(item => ResourceManifestSerializer.FromJson<BootstrapResourceDocument>(System.Text.Encoding.UTF8.GetString(item.Value))).ToArray();
        var storage = stored.Single(item => item.Kind == "Storage").Definition.GetProperty("connectedService").GetProperty("resourceRef");
        Assert.AreEqual("nantes-alertes-postgresql", storage.GetProperty("name").GetString());
        Assert.AreEqual("/instance", storage.GetProperty("scopeRef").GetString());
        var googleNews = stored.Single(item => item.Kind == "ConnectedService" && item.Metadata.Name == "rss-2-0-google-news");
        var httpType = googleNews.Definition.GetProperty("type").GetProperty("resourceRef");
        Assert.AreEqual("http-endpoint", httpType.GetProperty("name").GetString());
        Assert.AreEqual(ResourceScopeRef.Instance.Value, httpType.GetProperty("scopeRef").GetString());
        Assert.AreEqual(ResourceNamespace.Default.Value, httpType.GetProperty("namespace").GetString());
        Assert.AreEqual("1.0.0", httpType.GetProperty("version").GetString());
        Assert.IsTrue(stored.Where(item => item.Kind == "Agent").All(agent =>
            !agent.Definition.GetProperty("modelProfile").TryGetProperty("scopeRef", out _)));

        Assert.IsTrue(stored.All(document => BootstrapCompositionDependencyPlanner.Describe(document) is not null));
        var discovered = stored.Where(document => document.Kind == "ConnectedServiceOperationDiscovery")
            .SelectMany(document => BootstrapCompositionDependencyPlanner.Describe(document)!.Outputs).Select(output => output.Name).ToArray();
        CollectionAssert.AreEquivalent(new[] { "rss", "alertes" }, discovered);
        var binding = BootstrapCompositionDependencyPlanner.Describe(stored.Single(document =>
            document.Kind == "DataSourceQueryExposure" && document.Metadata.Name == "rss-2-0-actualites"))!
            .Requirements.Single().References.Single();
        Assert.AreEqual("rss-2-0-actualites", binding.Resource.Name);
        Assert.AreEqual(Identity.Namespace, binding.Resource.Namespace);

        var output = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_PACK_OUTPUT");
        if (!string.IsNullOrWhiteSpace(output))
            await File.WriteAllBytesAsync(output, zip.ToArray(), token);

        await VerifyUpgradeArchiveAsync(fileMap, manifest, main, second, ollama, foundry, token);
    }

    private static async Task VerifyUpgradeArchiveAsync(SortedDictionary<string, byte[]> installedFiles, PackManifest installed,
        PackProfilePin installedMain, PackProfilePin installedMarker, string[] ollama, string[] foundry, CancellationToken token)
    {
        var upgradedFiles = new SortedDictionary<string, byte[]>(installedFiles, StringComparer.Ordinal);
        var ollamaPath = AddQualificationModel(ollama, "ollama");
        var foundryPath = AddQualificationModel(foundry, "foundry");
        var markerInfrastructure = new BootstrapInfrastructureChoice([
            new("ollama", [ollamaPath], []), new("foundry", [foundryPath], [])
        ]);
        upgradedFiles[SecondRoot + "profile.json"] = Serialize(Manifest("qualification-marker", "Nantes qualification marker",
            UpgradeMarkerVersion, markerInfrastructure));
        var upgradedManifest = installed with
        {
            Metadata = installed.Metadata with { Version = UpgradeRelease },
            Definition = installed.Definition with
            {
                Profiles = [installed.Definition.Profiles![0], Entry("qualification-marker", UpgradeMarkerVersion, SecondRoot,
                    [SecondRoot + "marker.json", ollamaPath, foundryPath])]
            }
        };
        upgradedFiles["pack.json"] = Serialize(upgradedManifest);

        await using var zip = Archive(upgradedFiles);
        await using var repeated = Archive(upgradedFiles);
        CollectionAssert.AreEqual(zip.ToArray(), repeated.ToArray());
        var index = (await new ZipPackArchiveReader().ReadAsync(zip, $"nantes-{UpgradeRelease}.pack.zip", token)).ProfileIndex!;
        Assert.AreEqual(Identity, index.Identity);
        Assert.AreEqual(UpgradeRelease, index.Version);
        Assert.HasCount(2, index.Profiles);
        var main = index.Profiles.Single(profile => profile.Identity.Name == "nantes");
        Assert.AreEqual(installedMain.Identity, main.Identity);
        Assert.AreEqual(installedMain.Descriptor, main.Descriptor);
        CollectionAssert.AreEqual(installedMain.Resources.ToArray(), main.Resources.ToArray());
        var marker = index.Profiles.Single(profile => profile.Identity.Name == "qualification-marker");
        Assert.AreEqual(UpgradeMarkerVersion, marker.Identity.Version);
        Assert.HasCount(3, marker.Resources);
        Assert.AreEqual(installedMarker.Resources.Single(), marker.Resources.Single(resource => resource.Identity.Kind == "Schema"));
        Assert.HasCount(2, marker.Resources.Where(resource => resource.Identity.Kind == "ModelProfile"
            && resource.Identity.Name == UpgradeModelProfileName).ToArray());

        var output = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_UPGRADE_PACK_OUTPUT");
        if (!string.IsNullOrWhiteSpace(output))
            await File.WriteAllBytesAsync(output, zip.ToArray(), token);

        await VerifyDraftChainArchiveAsync(upgradedFiles, upgradedManifest, main, marker, markerInfrastructure, token);

        string AddQualificationModel(string[] variantFiles, string variant)
        {
            var sourcePath = variantFiles.Single(path => path.EndsWith("/nantes-tool-chat.json", StringComparison.Ordinal));
            var source = JsonSerializer.Deserialize<BootstrapResourceDocument>(installedFiles[sourcePath], Json)!;
            var definition = JsonNode.Parse(source.Definition.GetRawText())!.AsObject();
            definition["displayName"] = "Nantes qualification upgrade check";
            definition["model"] = JsonSerializer.SerializeToNode(new
            {
                name = new { valueFrom = new { configuration = UpgradeModelConfiguration, type = "string" } }
            }, Json);
            var path = $"{SecondRoot}{variant}/{UpgradeModelProfileName}.json";
            upgradedFiles.Add(path, Serialize(source with
            {
                Metadata = source.Metadata with { Name = UpgradeModelProfileName },
                Definition = JsonSerializer.SerializeToElement(definition, Json)
            }));
            return path;
        }
    }

    private static async Task VerifyDraftChainArchiveAsync(SortedDictionary<string, byte[]> upgradedFiles,
        PackManifest upgradedManifest, PackProfilePin upgradedMain, PackProfilePin upgradedMarker,
        BootstrapInfrastructureChoice markerInfrastructure, CancellationToken token)
    {
        const string storageName = "nantes-qualification-draft-storage";
        const string draftName = "nantes-qualification-store-profile-draft";
        const string storagePath = SecondRoot + "maintenance/storage.json";
        const string draftPath = SecondRoot + "maintenance/store-profile-draft.json";
        const string localTypeVersion = "1.0.0";
        const string localSchemaDigest = "sha256:51da7ceec6376f5f1caac4b422cfa832718adde8bb2de8fda7940d2aff2b043f";
        const string localContractDigest = "sha256:b64617f5b91617bc12d5ebd4856ff8866b777a77a0fa1f83a81f4c25fc186ec6";
        var storage = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StorageResourceKinds.Storage,
            Metadata = new() { Name = storageName, Namespace = Identity.Namespace },
            Definition = JsonSerializer.SerializeToElement(new
            {
                displayName = "Nantes qualification draft storage",
                type = new
                {
                    resourceRef = new
                    {
                        name = StoragePlatformResourceProvisioner.LocalTypeName,
                        version = localTypeVersion,
                        scopeRef = ResourceScopeRef.Instance.Value,
                        @namespace = ResourceNamespace.Default.Value,
                        schemaDigest = localSchemaDigest,
                        contractDigest = localContractDigest
                    }
                },
                configuration = new { },
                envelope = new { list = false, stat = false, read = false, write = false }
            }, Json)
        };
        var draft = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = StoreProfileKinds.Definition,
            Metadata = new() { Name = draftName, Namespace = Identity.Namespace },
            Definition = JsonSerializer.SerializeToElement(new
            {
                displayName = "Nantes qualification Store profile draft",
                storage = new ResourceReference(storageName, @namespace: Identity.Namespace),
                storeType = "local-content",
                storeTypeVersion = "1.0.0",
                options = new { },
                operations = new[] { new StoreOperationRequirement(AscStoreLifecycle.Ensure, AscStoreLifecycle.Profile, "1.0.0") }
            }, Json)
        };
        var upgradedProfiles = upgradedManifest.Definition.Profiles!;
        var files = new SortedDictionary<string, byte[]>(upgradedFiles, StringComparer.Ordinal)
        {
            [storagePath] = Serialize(storage),
            [draftPath] = Serialize(draft),
            [SecondRoot + "profile.json"] = Serialize(Manifest("qualification-marker", "Nantes qualification marker",
                DraftChainMarkerVersion, markerInfrastructure)),
            ["pack.json"] = Serialize(upgradedManifest with
            {
                Metadata = upgradedManifest.Metadata with { Version = DraftChainRelease },
                Definition = upgradedManifest.Definition with
                {
                    Profiles = [upgradedProfiles[0], Entry("qualification-marker", DraftChainMarkerVersion, SecondRoot,
                        [.. upgradedProfiles[1].Resources!, storagePath, draftPath])]
                }
            })
        };

        await using var zip = Archive(files);
        await using var repeated = Archive(files);
        CollectionAssert.AreEqual(zip.ToArray(), repeated.ToArray());
        var verified = await new ZipPackArchiveReader().ReadAsync(zip, $"nantes-{DraftChainRelease}.pack.zip", token);
        var index = verified.ProfileIndex!;
        Assert.AreEqual(Identity, index.Identity);
        Assert.AreEqual(DraftChainRelease, index.Version);
        Assert.HasCount(2, index.Profiles);
        var main = index.Profiles.Single(profile => profile.Identity.Name == "nantes");
        Assert.AreEqual(upgradedMain.Identity, main.Identity);
        Assert.AreEqual(upgradedMain.Descriptor, main.Descriptor);
        CollectionAssert.AreEqual(upgradedMain.Resources.ToArray(), main.Resources.ToArray());
        var marker = index.Profiles.Single(profile => profile.Identity.Name == "qualification-marker");
        Assert.AreEqual(DraftChainMarkerVersion, marker.Identity.Version);
        Assert.HasCount(5, marker.Resources);
        CollectionAssert.IsSubsetOf(upgradedMarker.Resources.ToArray(), marker.Resources.ToArray());
        var documents = verified.ProfileContents.Single(profile => profile.Pin.Identity == marker.Identity).Resources;
        var selectedStorage = ResourceManifestSerializer.FromJson<BootstrapResourceDocument>(documents.Single(document =>
            document.Name == storageName).Manifest.GetRawText());
        var selectedDraft = ResourceManifestSerializer.FromJson<BootstrapResourceDocument>(documents.Single(document =>
            document.Name == draftName).Manifest.GetRawText());
        var storageType = BootstrapCompositionDependencyPlanner.Describe(selectedStorage)!.Requirements.Single().References.Single();
        Assert.AreEqual(new ResourceReference(StoragePlatformResourceProvisioner.LocalTypeName, ResourceScopeRef.Instance,
            ResourceNamespace.Default), storageType.Resource);
        Assert.AreEqual(localTypeVersion, storageType.Version);
        Assert.AreEqual(localSchemaDigest, storageType.TypePin!.SchemaDigest);
        Assert.AreEqual(localContractDigest, storageType.TypePin.ContractDigest);
        Assert.IsTrue(StoreProfileBootstrapResourceHandler.IsPlannedLocalStorage(selectedStorage.Definition));
        Assert.IsFalse(selectedStorage.Definition.TryGetProperty("connectedService", out _));
        var envelope = selectedStorage.Definition.GetProperty("envelope");
        Assert.AreEqual(4, envelope.GetPropertyCount());
        Assert.IsTrue(envelope.EnumerateObject().All(property => property.Value.ValueKind == JsonValueKind.False));
        var dependency = BootstrapCompositionDependencyPlanner.Describe(selectedDraft)!.Requirements.Single().References.Single();
        Assert.AreEqual(new ResourceReference(storageName, @namespace: Identity.Namespace), dependency.Resource);
        var declaration = ResourceManifestSerializer.FromJson<StoreProfileBootstrapResourceHandler.Declaration>(selectedDraft.Definition.GetRawText());
        Assert.IsNull(declaration.Publish);
        Assert.AreEqual(new StoreOperationRequirement(AscStoreLifecycle.Ensure, AscStoreLifecycle.Profile, "1.0.0"), declaration.Operations.Single());
        StoreProfileImplementationResolver.ValidatePlannedLocal(declaration.StoreType, declaration.StoreTypeVersion,
            declaration.Options, declaration.Operations, declaration.MinimumDeletionGuarantee, envelope);

        var output = Environment.GetEnvironmentVariable("AGENTSTRATION_TEST_NANTES_DRAFT_CHAIN_PACK_OUTPUT");
        if (!string.IsNullOrWhiteSpace(output))
            await File.WriteAllBytesAsync(output, zip.ToArray(), token);
    }

    private static BootstrapResourceDocument Manifest(string name, string display, string version, BootstrapInfrastructureChoice? infrastructure) =>
        new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = "BootstrapProfile",
            Metadata = new() { Name = name, Namespace = Identity.Namespace },
            Definition = JsonSerializer.SerializeToElement(new
            {
                version,
                displayName = display,
                targetScope = "workspace",
                infrastructure
            }, Json)
        };

    private static PackProfileEntry Entry(string name, string version, string root, string[] resources) =>
        new() { Name = name, Namespace = Identity.Namespace.Value, Version = version, Path = root + "profile.json", Resources = resources };

    private static byte[] Serialize<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);

    private static MemoryStream Archive(IReadOnlyDictionary<string, byte[]> files)
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, bytes) in files)
            {
                var member = zip.CreateEntry(path, CompressionLevel.NoCompression);
                member.LastWriteTime = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var output = member.Open();
                output.Write(bytes);
            }
        stream.Position = 0;
        return stream;
    }

    public TestContext TestContext { get; set; }
}
