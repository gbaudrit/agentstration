using System.Net;
using System.Security.Cryptography;
using System.Text;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Sources;
using Agentstration.Sources.Contracts;
using static Agentstration.TestFixtures.SourceManifestFixtures;

namespace Agentstration.Sources.Tests;

[TestClass]
public sealed class SourceManifestBehaviorTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void VerificationIndexContractAcceptsMovingAndImmutableManifestLocations()
    {
        var index = new SourceVerificationIndexReader().Read($$"""
            apiVersion: agentstration.io/v1
            kind: VerifiedSourceIndex
            metadata:
              name: official
            definition:
              sources:
                - source:
                    publisher: agentstration
                    name: bootstrap-samples
                  version: "1"
                  manifestDigest: sha256:{{new string('a', 64)}}
                  publisher:
                    name: agentstration
                    displayName: Agentstration
                  manifestLocations:
                    - url: https://registry.agentstration.io/latest/source.yaml
                      mutable: true
                    - url: https://registry.agentstration.io/versions/1/source.yaml
                  evidence:
                    type: official-static-index
                    authority: agentstration
                  channels: []
            """);

        Assert.AreEqual(2, index.Definition.Sources.Single().ManifestLocations.Count);
        Assert.IsTrue(index.Definition.Sources.Single().ManifestLocations.Single(value => value.Mutable).Mutable);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ChannelCompatibilityUsesSemanticPrereleaseOrderingAndExclusiveMaximum()
    {
        var versions = new FakeAgentstrationVersionProvider();
        var evaluator = new SourceChannelCompatibilityEvaluator(versions);
        var channel = CompatibilityChannel("0.2.0-alpha.1", "0.2.0");

        versions.CurrentVersion = "0.2.0-alpha.0";
        Assert.AreEqual(SourceChannelCompatibilityStatus.Incompatible, evaluator.Evaluate(channel).Status);
        versions.CurrentVersion = "0.2.0-alpha.1+build.42";
        Assert.AreEqual(SourceChannelCompatibilityStatus.Compatible, evaluator.Evaluate(channel).Status);
        versions.CurrentVersion = "0.2.0-beta.1";
        Assert.AreEqual(SourceChannelCompatibilityStatus.Compatible, evaluator.Evaluate(channel).Status);
        versions.CurrentVersion = "0.2.0";
        Assert.AreEqual(SourceChannelCompatibilityStatus.Incompatible, evaluator.Evaluate(channel).Status);
        versions.CurrentVersion = null;
        Assert.AreEqual(SourceChannelCompatibilityStatus.CompatibilityUnknown, evaluator.Evaluate(channel).Status);
        var unknownError = Assert.ThrowsExactly<SourceValidationException>(() => evaluator.RequireCompatible(channel));
        Assert.AreEqual("source_channel_compatibility_unknown", unknownError.Code);

        var openEnded = CompatibilityChannel("0.2.0-alpha.1", null);
        versions.CurrentVersion = "99.0.0";
        Assert.AreEqual(SourceChannelCompatibilityStatus.Compatible, evaluator.Evaluate(openEnded).Status);
    }

    [TestMethod]
    [TestCategory("Unit")]
    [DataRow("0.2.0-alpha.1", "0.02.0", "source_compatibility_version_invalid")]
    [DataRow("      compatibility:\n        agentstration:\n          minVersion: 0.2.0-alpha.1\n", "",
        "source_channel_compatibility_missing")]
    [DataRow("minVersion: 0.2.0-alpha.1", "minVersion: 0.2.0\n          maxVersionExclusive: 0.2.0-alpha.1",
        "source_compatibility_interval_invalid")]
    public void ReaderRejectsInvalidCompatibilityVersionsAndIntervals(string original, string replacement, string code)
    {
        var manifest = Manifest("invalid", "Name", includeChannel: true)
            .Replace(original, replacement, StringComparison.Ordinal);

        var error = Assert.ThrowsExactly<SourceValidationException>(() => new SourceManifestReader().Read(manifest));

        Assert.AreEqual(code, error.Code);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void CatalogManifestRejectsNonCanonicalAndMissingDefaultLocales()
    {
        var reader = new SourceCatalogManifestReader();
        var nonCanonical = Assert.ThrowsExactly<SourceValidationException>(() => reader.ReadBootstrapCatalog(
            reader.ReadCatalog(
                BootstrapCatalog().Replace("fr-FR", "fr-fr", StringComparison.Ordinal),
                SourceCatalogKinds.Bootstrap)));
        Assert.AreEqual("source_catalog_locale_invalid", nonCanonical.Code);

        var missingDefault = Assert.ThrowsExactly<SourceValidationException>(() => reader.ReadBootstrapCatalog(
            reader.ReadCatalog(
                BootstrapCatalog().Replace("defaultLocale: fr-FR", "defaultLocale: de-DE", StringComparison.Ordinal),
                SourceCatalogKinds.Bootstrap)));
        Assert.AreEqual("source_catalog_default_locale_missing", missingDefault.Code);
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void SourceResourceFamilySupportsEveryOwnershipScope()
    {
        var kinds = new[]
        {
            SourceResourceKinds.Source,
            SourceResourceKinds.SourceVersion,
            SourceResourceKinds.SourceConfiguration,
            SourceResourceKinds.SourceObservedState,
            SourceResourceKinds.SourceImportRecord,
            SourceResourceKinds.SourceChannelSnapshot,
            SourceResourceKinds.SourceChannelObservedState,
            SourceResourceKinds.SourceChannelRefreshRecord
        };

        foreach (var kind in kinds)
            CollectionAssert.AreEquivalent(
                new[] { ResourceScopeKind.Instance, ResourceScopeKind.Tenant, ResourceScopeKind.Workspace },
                ResourceScopePolicy.AllowedScopes(kind).ToArray());
    }

    [TestMethod]
    [TestCategory("Unit")]
    public void ReaderRequiresOneBoundedNativeEnvelopeAndProducesCanonicalDigest()
    {
        var reader = new SourceManifestReader();
        var parsed = reader.Read(Manifest("1", "Name", includeChannel: false));
        var reordered = reader.Read("""
            definition:
              catalogs: []
              channels: []
              bindings: []
              publisher: { name: agentstration }
              displayName: Name
              version: "1"
            metadata: { name: official-samples }
            kind: SourceVersion
            apiVersion: agentstration.io/v1
            """);
        Assert.AreEqual(parsed.Digest, reordered.Digest);
        Assert.ThrowsExactly<SourceValidationException>(() => reader.Read(Manifest("1", "Name", false) + "\n---\n{}"));
        Assert.ThrowsExactly<SourceValidationException>(() => reader.Read("apiVersion: agentstration.io/v1\nkind: SourceVersion\nmetadata: { name: x }\nspec: {}"));
        Assert.ThrowsExactly<SourceValidationException>(() => reader.Read(Manifest("1", "Name", false).Replace("catalogs: []", "catalogues: []", StringComparison.Ordinal)));
        Assert.ThrowsExactly<SourceValidationException>(() => reader.Read(new string('x', SourceManifestReader.MaximumManifestBytes + 1)));
    }

    private static SourceChannelDefinition CompatibilityChannel(string minimum, string? maximum) => new()
    {
        Name = "stable",
        Compatibility = new() { Agentstration = new() { MinVersion = minimum, MaxVersionExclusive = maximum } },
        Provider = new() { Binding = "git-distribution" },
        Configuration = new()
        {
            OptionSet = "git/source-channel",
            Version = "1.0",
            SchemaDigest = "sha256:test"
        }
    };

    private sealed class FakeAgentstrationVersionProvider : IAgentstrationVersionProvider
    {
        public string? CurrentVersion { get; set; } = "0.2.0-alpha.1";
    }

    private static string Digest(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
