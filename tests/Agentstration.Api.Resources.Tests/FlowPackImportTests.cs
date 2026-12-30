using System.Text.Json;
using System.Text.Json.Nodes;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Abstractions;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Infrastructure.Packs;
using Agentstration.Packs;
using Agentstration.Packs.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using static Agentstration.TestFixtures.PackArchiveFixtures;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Integration")]
public sealed class FlowPackImportTests
{
    private static readonly ResourceScopeRef Scope = ResourceScopeRef.Workspace(Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"));
    private static readonly PackIdentity Pack = new("agentstration", "test-pack");
    private static readonly FlowId Id = new("sample-flow", Pack.Namespace);
    private static readonly string[] States = ["omitted", "empty", "replace", "null-map", "null-entry", "strings"];

    public static IEnumerable<(string Format, string Tags, string Annotations)> ImportCases() =>
        from format in new[] { "json", "yaml" }
        from tags in States
        from annotations in States
        select (format, tags, annotations);

    [TestMethod]
    [DynamicData(nameof(ImportCases))]
    public async Task PackUpdateAppliesOnlySuppliedMapsAndRejectsNullBeforeAnyWrite(
        string format, string tags, string annotations)
    {
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            services.AddSqliteFlowStorage($"Data Source={Path.Combine(directory.FullName, "flow.db")};Pooling=False");
            await using var provider = services.BuildServiceProvider();
            var governance = new ResourceGovernanceContext();
            var flows = new FlowService(provider.GetRequiredService<IFlowRepository>(), TimeProvider.System, [],
                schemaBindingResolver: null!, governanceContext: governance);
            await flows.InitializeAsync(default);
            var scopes = new Mock<IResourceScopeOperations>(MockBehavior.Strict);
            scopes.Setup(value => value.DefaultScopeRef(FlowResourceKinds.Flow)).Returns(Scope);
            var handler = new FlowPackResourceHandler(flows, Mock.Of<IFlowDefinitionValidator>(), TimeProvider.System, scopes.Object);

            var initial = await ReadArchiveAsync(format, "1.0.0", "initial", "initial");
            ManagedPackResource installed;
            using (governance.Push(ResourceGovernance.Pack("install-a", Pack.Name, "1.0.0")))
                installed = await handler.InstallAsync(initial, Pack, Id.Namespace, "1.0.0", default);
            var before = await flows.GetExactAsync(Scope, Id, default);
            var first = await flows.GetVersionExactAsync(Scope, Id, "1.0.0", default);
            Assert.IsNotNull(before);
            Assert.IsNotNull(first);
            Assert.AreEqual(installed.VersionToken, before.ETag);
            Assert.IsTrue(before.Value.Governance.IsManaged);
            AssertMaps(before.Value.ResourceMetadata, "omitted", "omitted");

            var incoming = await ReadArchiveAsync(format, "2.0.0", tags, annotations);
            var plan = new PackResourcePlan(Id.Namespace, [incoming], [], Managed: true);
            using var manager = governance.Push(ResourceGovernance.Pack("install-a", Pack.Name, "2.0.0"));
            Task Validate() => handler.ValidateAsync(incoming, plan, default);
            Task<ManagedPackResource> Apply() => handler.UpdateAsync(incoming, installed, Pack, "2.0.0", default);
            var invalid = tags is "null-map" or "null-entry" || annotations is "null-map" or "null-entry";
            if (invalid)
            {
                var preview = await Assert.ThrowsExactlyAsync<FlowValidationException>(Validate);
                var apply = await Assert.ThrowsExactlyAsync<FlowValidationException>(Apply);
                Assert.AreEqual("invalid_flow_metadata", preview.Code);
                Assert.AreEqual(preview.Code, apply.Code);
                var unchanged = await flows.GetExactAsync(Scope, Id, default);
                Assert.AreEqual(before.ETag, unchanged!.ETag);
                Assert.AreEqual(before.Value.MetadataETag, unchanged.Value.MetadataETag);
                AssertMaps(unchanged.Value.ResourceMetadata, "omitted", "omitted");
                Assert.IsNull(await flows.GetVersionExactAsync(Scope, Id, "2.0.0", default));
            }
            else
            {
                await Validate();
                var updated = await Apply();
                var owner = await flows.GetExactAsync(Scope, Id, default);
                Assert.IsNotNull(owner);
                Assert.AreEqual(updated.VersionToken, owner.ETag);
                Assert.AreEqual(before.Value.Uid, owner.Value.Uid);
                Assert.AreEqual("2.0.0", owner.Value.ActiveVersion);
                AssertMaps(owner.Value.ResourceMetadata, tags, annotations);
                var published = await flows.GetVersionExactAsync(Scope, Id, "2.0.0", default);
                Assert.IsNotNull(published);
                Assert.AreEqual("2.0.0", published.Value.Metadata[PackProvenanceAnnotations.Version]);
                Assert.AreEqual("datasource.acquisition/v1", published.Value.Metadata[FlowMetadataKeys.Contract]);
                Assert.IsFalse(published.Value.Metadata.ContainsKey("team"));
                Assert.IsFalse(published.Value.Metadata.ContainsKey("description"));
            }

            var original = await flows.GetVersionExactAsync(Scope, Id, "1.0.0", default);
            Assert.AreEqual(first.ETag, original!.ETag);
            Assert.AreEqual(first.Value.DefinitionHash, original.Value.DefinitionHash);
            Assert.AreEqual("1.0.0", original.Value.Metadata[PackProvenanceAnnotations.Version]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static void AssertMaps(ResourceMetadata metadata, string tags, string annotations)
    {
        Assert.AreEqual(Id.Namespace, metadata.Namespace);
        Assert.AreEqual(Id.Value, metadata.Name);
        AssertMap(metadata.Tags, tags, "team", "ops", "priority", "old");
        AssertMap(metadata.Annotations, annotations, "description", "old", "owner", "ops");
    }

    private static void AssertMap(IReadOnlyDictionary<string, string> actual, string state, string key,
        string initialValue, string otherKey, string otherValue)
    {
        switch (state)
        {
            case "omitted":
                Assert.HasCount(2, actual);
                Assert.AreEqual(initialValue, actual[key]);
                Assert.AreEqual(otherValue, actual[otherKey]);
                break;
            case "empty":
                Assert.IsEmpty(actual);
                break;
            case "replace":
                Assert.HasCount(1, actual);
                Assert.AreEqual("updated", actual[key]);
                break;
            case "strings":
                Assert.HasCount(3, actual);
                Assert.AreEqual("null", actual[key]);
                Assert.AreEqual("true", actual["flag"]);
                Assert.AreEqual("012", actual["count"]);
                break;
            default:
                Assert.Fail($"Unexpected successful import of {state}.");
                break;
        }
    }

    private static async Task<PackResourceDocument> ReadArchiveAsync(string format, string version, string tags, string annotations)
    {
        var metadata = new JsonObject { ["name"] = Id.Value, ["namespace"] = "default" };
        AddMap(metadata, "tags", "team", tags);
        AddMap(metadata, "annotations", "description", annotations);
        var definition = new
        {
            version,
            spec = new { flowKind = "direct", target = new { kind = "agent", id = "assistant" } },
            metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "datasource.acquisition/v1" }
        };
        var manifest = format == "json"
            ? JsonSerializer.Serialize(new { apiVersion = ResourceApiVersions.CoreV1, kind = FlowResourceKinds.Flow, metadata, definition })
            : $$"""
                apiVersion: agentstration.io/v1
                kind: Flow
                metadata:
                {{string.Join("\n", metadata.Select(pair => $"  {pair.Key}: {pair.Value?.ToJsonString() ?? "null"}"))}}
                definition: {{JsonSerializer.Serialize(definition)}}
                """;
        var path = $"resources/flow.{format}";
        await using var archive = CreateZip(new Dictionary<string, string>
        {
            ["pack.yaml"] = Manifest(path),
            [path] = manifest
        });
        var pack = await new ZipPackArchiveReader().ReadAsync(archive, "test.zip", default);
        return pack.Resources.Single();
    }

    private static void AddMap(JsonObject metadata, string name, string key, string state)
    {
        if (state == "omitted") return;
        metadata[name] = state switch
        {
            "initial" when name == "tags" => new JsonObject { ["team"] = "ops", ["priority"] = "old" },
            "initial" => new JsonObject { ["description"] = "old", ["owner"] = "ops" },
            "empty" => new JsonObject(),
            "replace" => new JsonObject { [key] = "updated" },
            "null-map" => null,
            "null-entry" => new JsonObject { [key] = null },
            "strings" => new JsonObject { [key] = "null", ["flag"] = "true", ["count"] = "012" },
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
    }
}
