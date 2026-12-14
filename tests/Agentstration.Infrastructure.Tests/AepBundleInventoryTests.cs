using Agentstration.Extensions.Contracts;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Resources;
using Agentstration.Tools;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Unit")]
public sealed class AepBundleInventoryTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(new Guid("00000000-0000-0000-0000-000000000001"));
    private static readonly Guid ToolSetId = new("00000000-0000-0000-0000-000000000002");

    [TestMethod]
    public void MatchingDraftRetainsItsRecordedIdentityVersionAndDefinitionHash()
    {
        var recorded = new ExtensionManagedResource
        {
            Kind = ToolResourceKinds.ToolSet,
            Namespace = ResourceNamespace.Parse("crawl"),
            Name = "crawl-tools",
            ScopeRef = Scope,
            Uid = ToolSetId,
            Generation = 7,
            Version = "1.0.0",
            DefinitionHash = "b41126bcbe205e2710be7498c9c988caff4339f4e01f2c5e1edb342ab2fff159",
            Published = false
        };

        var observed = AepBundleInventory.Describe(ToolSet(), Scope);

        Assert.AreEqual(recorded, observed);
        AepBundleInventory.VerifyRecordedResources([recorded], [observed]);
    }

    [TestMethod]
    [DataRow("Changed display name", 7, false)]
    [DataRow("Crawl tools", 8, true)]
    public void ChangedToolSetDefinitionOrGenerationReportsResourceDrift(string displayName, int generation, bool sameDefinitionHash)
    {
        var original = ToolSet();
        var recorded = AepBundleInventory.Describe(original, Scope);
        var changed = original with
        {
            Definition = original.Definition with { DisplayName = displayName },
            Generation = generation
        };

        var observed = AepBundleInventory.Describe(changed, Scope);
        var error = Assert.ThrowsExactly<AepBundleConflictException>(
            () => AepBundleInventory.VerifyRecordedResources([recorded], [observed]));

        Assert.AreEqual("extension_bundle_resource_drift", error.Code);
        Assert.AreEqual((long)generation, observed.Generation);
        Assert.AreEqual(sameDefinitionHash, recorded.DefinitionHash == observed.DefinitionHash);
    }

    [TestMethod]
    public void ChangedToolSetVersionIsRejectedEvenWhenTheRecordedDefinitionHashMatches()
    {
        var original = ToolSet();
        var recorded = AepBundleInventory.Describe(original, Scope);
        var changed = original with { Definition = original.Definition with { Version = "2.0.0" } };

        var observed = AepBundleInventory.Describe(changed, Scope);

        Assert.AreEqual("2.0.0", observed.Version);
        Assert.AreNotEqual(recorded.DefinitionHash, observed.DefinitionHash);
        foreach (var previous in new[] { recorded, recorded with { DefinitionHash = observed.DefinitionHash } })
        {
            var error = Assert.ThrowsExactly<AepBundleConflictException>(
                () => AepBundleInventory.VerifyRecordedResources([previous], [observed]));
            Assert.AreEqual("extension_bundle_resource_drift", error.Code);
        }
    }

    private static ToolSetResource ToolSet() => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = ToolResourceKinds.ToolSet,
        Metadata = new() { Name = "crawl-tools", Namespace = ResourceNamespace.Parse("crawl") },
        ScopeRef = Scope,
        Uid = ToolSetId,
        Generation = 7,
        Definition = new() { DisplayName = "Crawl tools", Version = "1.0.0" }
    };
}
