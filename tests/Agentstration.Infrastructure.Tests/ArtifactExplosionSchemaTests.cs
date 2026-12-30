using System.Globalization;
using System.Text.Json;
using Agentstration.DataSources.Contracts;
using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;

namespace Agentstration.Management.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class ArtifactExplosionSchemaTests
{
    private const string ParentArtifactId = "alerts-records";
    private const string ItemPath = "/properties/results/items";
    private static readonly JsonElement Envelope = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"results":{"type":"array","items":{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}}},"required":["results"]}
        """);
    private static readonly RequestContext Caller = new(Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000002"), Guid.Parse("30000000-0000-0000-0000-000000000003"));

    [TestMethod]
    [DataRow("none")]
    [DataRow("inline")]
    [DataRow("shared")]
    public async Task ManifestItemsCarryOnlyTheSelectedSchemaEvidence(string mode)
    {
        var input = await ConsumedAcquisitionAsync();
        var published = PublishedItem("knowledge-envelope", "2.0.0", Guid.Parse("50000000-0000-0000-0000-000000000005"));
        var selected = mode switch
        {
            "none" => null,
            "inline" => Inline(published.Content),
            "shared" => published,
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };

        var manifest = await ExpandAsync(input, selected);

        var children = manifest.GetProperty("artifacts");
        Assert.AreEqual(2, children.GetArrayLength());
        Assert.AreNotEqual(children[0].GetProperty("artifactId").GetString(), children[1].GetProperty("artifactId").GetString());
        for (var index = 0; index < children.GetArrayLength(); index++)
        {
            var child = children[index];
            var provenance = child.GetProperty("provenance");
            Assert.AreEqual(ParentArtifactId, provenance.GetProperty("inputArtifactId").GetString());
            Assert.AreEqual(input.Digest, provenance.GetProperty("inputSha256").GetString());
            Assert.AreEqual(index.ToString(CultureInfo.InvariantCulture), provenance.GetProperty("expansionKey").GetString());
            using var content = JsonDocument.Parse(Convert.FromBase64String(child.GetProperty("contentBase64").GetString()!));
            Assert.AreEqual(index == 0 ? "a" : "b", content.RootElement.GetProperty("id").GetString());

            var contract = child.GetProperty("dataContract").Deserialize<ResolvedDataContract>(JsonSerializerOptions.Web);
            var records = JsonRecordProjection.Normalize(content.RootElement, contract);
            Assert.IsNull(records.CollectionContract.SchemaEvidence);
            if (selected is null)
            {
                Assert.IsNull(contract);
                Assert.IsNull(records.RecordContract.SchemaEvidence);
                continue;
            }

            Assert.IsTrue(contract!.Validated);
            Assert.IsTrue(JsonElement.DeepEquals(selected.Content, records.RecordContract.Schema!.Value));
            var evidence = records.RecordContract.SchemaEvidence;
            if (mode == "inline") Assert.IsNull(evidence);
            else
            {
                Assert.IsNotNull(evidence);
                Assert.AreEqual(published.Source!.Name, evidence.Name);
                Assert.AreEqual(published.Source.Version, evidence.Version);
                Assert.AreEqual(published.SchemaUid, evidence.SchemaUid);
                Assert.AreEqual(ItemPath, evidence.SchemaPath);
                Assert.AreEqual(published.ParentDefinitionHash, evidence.ParentDefinitionHash);
                Assert.AreEqual(published.DefinitionHash, evidence.DefinitionHash);
            }
        }
    }

    [TestMethod]
    public async Task IncompatibleInlineItemSchemaRejectsTheManifest()
    {
        var input = await ConsumedAcquisitionAsync();
        var integer = Inline(JsonSerializer.Deserialize<JsonElement>("""{"type":"integer"}"""));

        var error = await Assert.ThrowsExactlyAsync<TransformationFunctionException>(() => ExpandAsync(input, integer));

        Assert.AreEqual("function_artifact_invalid", error.Code);
    }

    [TestMethod]
    public async Task JoinedCollectionsProduceOneOrderedPublishableArtifact()
    {
        var execution = new NativeFunctionExecutionContext();
        using var invocation = execution.Enter("reconcile-measurements", new Dictionary<string, SchemaBindingSnapshot>());
        var current = new CurrentRequestContext();
        using var scope = current.Push(Caller);
        var function = new ArtifactExplodeFunction(null!, null!, current, current, execution);
        var input = JsonSerializer.Deserialize<JsonElement>("""
            {"value":{"content":[[{"temperature":17}],[],[{"temperature":12},{"temperature":15}]]},
             "path":"","mode":"concatenateArrays","maximumOutputs":1}
            """);
        var manifest = await function.ExecuteAsync(input, default);

        var child = manifest.GetProperty("artifacts").EnumerateArray().Single();
        Assert.AreEqual("publishable", child.GetProperty("disposition").GetString());
        using var content = JsonDocument.Parse(Convert.FromBase64String(child.GetProperty("contentBase64").GetString()!));
        CollectionAssert.AreEqual(new[] { 17, 12, 15 }, content.RootElement.EnumerateArray()
            .Select(record => record.GetProperty("temperature").GetInt32()).ToArray());
        var invalid = JsonSerializer.Deserialize<JsonElement>("""
            {"value":{"content":[[],{"temperature":17}]},"path":"","mode":"concatenateArrays"}
            """);
        var error = await Assert.ThrowsExactlyAsync<TransformationFunctionException>(() => function.ExecuteAsync(invalid, default).AsTask());
        Assert.AreEqual("function_explode_collection_required", error.Code);
    }

    private static async Task<DataSourceConsumedArtifact> ConsumedAcquisitionAsync()
    {
        var source = PublishedItem("source-envelope", "1.0.0", Guid.Parse("40000000-0000-0000-0000-000000000004"));
        var execution = new NativeFunctionExecutionContext();
        using var invocation = execution.Enter("source-selection", new Dictionary<string, SchemaBindingSnapshot> { ["itemSchema"] = source });
        // The raw JSON acquisition and the consumed inline manifest never open staged or durable content.
        var function = new JsonExplodeFunction(null!, null!, null!, null!, execution);
        var output = await function.ExecuteAsync(JsonSerializer.SerializeToElement(new
        {
            value = new { results = new[] { new { id = "a" }, new { id = "b" } } },
            path = "/results",
            itemSchema = new SchemaBinding { Reference = source.Source }
        }, JsonSerializerOptions.Web), default);
        var records = JsonRecordProjection.Parse(output)!;
        var acquisition = new DataSourceAcquisitionResource
        {
            Uid = Guid.Parse("60000000-0000-0000-0000-000000000006"),
            ApiVersion = ResourceApiVersions.CoreV1,
            DataSourceScopeRef = ResourceScopeRef.Workspace(Caller.WorkspaceId),
            DataSourceUid = Guid.Parse("70000000-0000-0000-0000-000000000007"),
            DataSourceName = "alerts",
            DataSourceNamespace = ResourceNamespace.Default,
            DataSourceGeneration = 1,
            FlowRunId = "source-run",
            State = DataSourceAcquisitionState.Succeeded,
            CorrelationId = "alerts-run",
            RequestHash = "request",
            CreatedBy = Caller.PrincipalId,
            TenantId = Caller.TenantId,
            WorkspaceId = Caller.WorkspaceId,
            CreatedAt = DateTimeOffset.UnixEpoch,
            RecordContract = records.RecordContract,
            Manifest = new()
            {
                Artifacts = [new() { ArtifactId = ParentArtifactId,
                Kind = DataSourceArtifactKind.Durable, Disposition = DataSourceArtifactDisposition.Publishable }]
            }
        };
        var artifact = DataSourceDatasetContent.Artifacts(acquisition, records.Value).Single();
        Assert.AreEqual(source.SchemaUid, artifact.RecordContract?.SchemaEvidence?.SchemaUid);
        return artifact;
    }

    private static async Task<JsonElement> ExpandAsync(DataSourceConsumedArtifact artifact, SchemaBindingSnapshot? selected)
    {
        var input = new Dictionary<string, object> { ["value"] = new { artifacts = new[] { artifact } }, ["path"] = "" };
        var bindings = new Dictionary<string, SchemaBindingSnapshot>();
        if (selected is not null)
        {
            bindings["itemSchema"] = selected;
            input["itemSchema"] = selected.Source is { } source ? new SchemaBinding { Reference = source }
                : new SchemaBinding { Inline = new() { Format = selected.Format, Content = selected.Content } };
        }
        var execution = new NativeFunctionExecutionContext();
        using var invocation = execution.Enter("knowledge-expansion", bindings);
        var current = new CurrentRequestContext();
        using var scope = current.Push(Caller);
        var function = new ArtifactExplodeFunction(null!, null!, current, current, execution);
        return await function.ExecuteAsync(JsonSerializer.SerializeToElement(input, JsonSerializerOptions.Web), default);
    }

    private static SchemaBindingSnapshot Inline(JsonElement content) => new("$.itemSchema", SchemaFormatIds.JsonSchema,
        null, content, JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, null, content));

    private static SchemaBindingSnapshot PublishedItem(string name, string version, Guid uid) =>
        Inline(JsonSchemaSelection.Select(Envelope, ItemPath)) with
        {
            Source = new()
            {
                Name = name,
                Version = version,
                Namespace = ResourceNamespace.Default,
                ScopeRef = ResourceScopeRef.Instance,
                SchemaPath = ItemPath
            },
            SchemaUid = uid,
            SchemaGeneration = 1,
            ParentDefinitionHash = JsonSchemaSelection.DefinitionHash(SchemaFormatIds.JsonSchema, null, Envelope, published: true)
        };
}
