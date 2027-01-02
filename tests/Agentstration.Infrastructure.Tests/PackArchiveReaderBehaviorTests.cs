using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.Resources;
using static Agentstration.TestFixtures.PackArchiveFixtures;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
public sealed class PackArchiveReaderBehaviorTests
{
    [TestMethod]
    [TestCategory("Unit")]
    public void PackDefinitionDefaultsToWorkspaceScope()
    {
        Assert.AreEqual(ResourceScopeKind.Workspace, new PackDefinition().TargetScope);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ArchiveReaderRejectsParentTraversal()
    {
        await using var archive = CreateZip(new Dictionary<string, string>
        {
            ["pack.yaml"] = Manifest("../agent.yaml"),
            ["../agent.yaml"] = Resource("Agent", "unsafe")
        });

        var exception = await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            new ZipPackArchiveReader().ReadAsync(archive, "unsafe.zip", default));

        Assert.AreEqual("pack_archive_path_invalid", exception.Code);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ArchiveReaderPreservesYamlScalarTypes()
    {
        await using var archive = CreateZip(new Dictionary<string, string>
        {
            ["pack.yaml"] = Manifest("profiles/runtime.yaml"),
            ["profiles/runtime.yaml"] = """
                apiVersion: agentstration.io/v1
                kind: RuntimeProfile
                metadata:
                  name: typed-runtime
                definition:
                  displayName: Typed Runtime
                  runtimeType: microsoft-agent-framework
                  enabled: true
                  retryCount: 3
                """
        });

        var parsed = await new ZipPackArchiveReader().ReadAsync(archive, "typed.zip", default);
        var definition = parsed.Resources.Single().Manifest.GetProperty("definition");

        Assert.IsNull(parsed.ProfileIndex);
        Assert.AreEqual(JsonValueKind.True, definition.GetProperty("enabled").ValueKind);
        Assert.AreEqual(JsonValueKind.Number, definition.GetProperty("retryCount").ValueKind);
    }

    [TestMethod]
    [TestCategory("Component")]
    public async Task ArchiveReaderRejectsLegacyPackSpecEnvelope()
    {
        await using var archive = CreateZip(new Dictionary<string, string>
        {
            ["pack.yaml"] = """
                apiVersion: agentstration.io/v1
                kind: Pack
                metadata:
                  name: legacy-pack
                  publisher: agentstration
                  version: 1.0.0
                spec:
                  resources: []
                """
        });

        var exception = await Assert.ThrowsExactlyAsync<PackValidationException>(() =>
            new ZipPackArchiveReader().ReadAsync(archive, "legacy.zip", default));

        Assert.AreEqual("pack_definition_missing", exception.Code);
        StringAssert.Contains(exception.Message, "legacy 'spec'");
    }
}
