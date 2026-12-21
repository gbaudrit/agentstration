using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Functions;
using Agentstration.Functions.Abstractions;
using Agentstration.Functions.Builtins;
using Agentstration.Functions.Contracts;
using Agentstration.Identity;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Schemas;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Moq;

namespace Agentstration.Infrastructure.Tests;

[TestClass]
[TestCategory("Component")]
public sealed class DataSourceArtifactExpansionTests
{
    private static readonly ResourceScopeRef Owner = ResourceScopeRef.Instance;
    private static readonly RequestContext Caller = new(
        Guid.Parse("03229929-2aa4-473c-919b-7cae8abeff22"),
        Guid.Parse("f25475cf-2816-405d-bd01-02ea230ea42e"),
        Guid.Parse("e0e759b3-2b12-431e-8992-3d4993f83a18"));

    [TestMethod]
    public async Task ProjectedSequenceExpandsAndConsumesIndependentObjectsWithDerivedContracts()
    {
        var context = new CurrentRequestContext();
        using var requestScope = context.PushInstance(Caller);
        var sequences = CreateSequenceService(context);
        var raw = Json("""{"items":[{"title":"first","discard":1},{"title":"second","description":"optional","discard":2}]}""");
        var schema = Json("""
            {"type":"object","properties":{"items":{"type":"array","items":{
            "type":"object","properties":{"title":{"type":"string"},"description":{"type":"string"},"discard":{"type":"integer"}},
            "required":["title"]}}},"required":["items"]}
            """);
        FlowCompositionCall[] calls =
        [
            new() { Function = new("json-explode-builtin", "1.0.0", Owner), Parameters = Json("""{"path":"/items"}""") },
            new() { Function = new("json-project-builtin", "1.0.0", Owner), Parameters = Json("""{"paths":["/title","/description"]}""") },
            new() { Function = new("artifact-explode-builtin", "1.0.0", Owner), Parameters = Json("""{"path":"","mode":"arrayItems"}""") }
        ];
        var request = new SourceSequenceRequest(Owner, ResourceNamespace.Default, calls, SourceSequenceService.Inline(schema, "declared/news"));

        var analysis = await sequences.AnalyzeAsync(request, default);
        var replay = await sequences.ReplayAsync(request, raw, "news-sample", default);

        var analyzedExpansion = analysis.Steps[2];
        Assert.IsNull(analyzedExpansion.ConfigurationError);
        Assert.AreEqual("", analyzedExpansion.Collections.Single().DataPath);
        Assert.IsNotNull(analyzedExpansion.Output?.ArtifactContent);
        var itemSchema = analyzedExpansion.Output.ArtifactContent.Content;
        CollectionAssert.AreEquivalent(new[] { "title", "description" }, itemSchema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray());
        Assert.AreEqual("title", itemSchema.GetProperty("required").EnumerateArray().Single().GetString());
        Assert.IsNull(replay.ErrorCode, $"Replay stopped at step {replay.FailedPosition}.");
        Assert.AreEqual(2, replay.Values[^1].GetProperty("artifacts").GetArrayLength());
        var expanded = DataSourceDatasetAcquisitionService.ExpandedOutput(replay.Values[^1]);
        Assert.IsNotNull(expanded);
        var (records, metadata) = expanded.Value;
        var expected = Json("""[{"title":"first"},{"title":"second","description":"optional"}]""");
        Assert.IsTrue(JsonElement.DeepEquals(expected, records.Value));
        Assert.AreNotEqual(metadata[0].Identity, metadata[1].Identity);
        Assert.AreEqual("0", metadata[0].Provenance!["expansionKey"]);
        Assert.AreEqual("1", metadata[1].Provenance!["expansionKey"]);
        foreach (var member in metadata)
        {
            Assert.IsNotNull(member.DataContract);
            Assert.IsNotNull(member.DataContract.Derivation);
            Assert.IsTrue(JsonElement.DeepEquals(itemSchema, member.DataContract.Schema!.Value));
        }

        var acquisition = new DataSourceAcquisitionResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = DataSourceResourceKinds.DataSourceAcquisition,
            Uid = Guid.Parse("60000000-0000-0000-0000-000000000006"),
            DataSourceScopeRef = Owner,
            DataSourceUid = Guid.Parse("70000000-0000-0000-0000-000000000007"),
            DataSourceName = "expanded-news",
            DataSourceNamespace = ResourceNamespace.Default,
            DataSourceGeneration = 1,
            WorkspaceId = Caller.WorkspaceId,
            TenantId = Caller.TenantId,
            CreatedBy = Caller.PrincipalId,
            CreatedAt = DateTimeOffset.UnixEpoch,
            State = DataSourceAcquisitionState.Succeeded,
            FlowRunId = "news-run",
            CorrelationId = "news",
            RequestHash = "accepted-request",
            RecordContract = records.RecordContract,
            ExpandedArtifacts = metadata
        };
        var directId = "direct-" + acquisition.Uid.ToString("N");
        var direct = DataSourceDatasetContent.Artifacts(acquisition, records.Value);
        AssertConsumed(direct, [$"{directId}-0", $"{directId}-1"], metadata, expected);

        var retained = acquisition with
        {
            Manifest = new()
            {
                Artifacts =
                [
                    new() { ArtifactId = "stored-first", Kind = DataSourceArtifactKind.Durable,
                        Disposition = DataSourceArtifactDisposition.Publishable, Digest = StorageRecordSets.Digest(StorageDocumentEncoding.Encode(expected[0])) },
                    new() { ArtifactId = "stored-second", Kind = DataSourceArtifactKind.Durable,
                        Disposition = DataSourceArtifactDisposition.Publishable, Digest = StorageRecordSets.Digest(StorageDocumentEncoding.Encode(expected[1])) }
                ]
            }
        };
        AssertConsumed(DataSourceDatasetContent.Artifacts(retained, records.Value), ["stored-first", "stored-second"], metadata, expected);
    }

    private static void AssertConsumed(IReadOnlyList<DataSourceConsumedArtifact> consumed, string[] ids,
        IReadOnlyList<DataSourceExpandedArtifact> metadata, JsonElement expected)
    {
        CollectionAssert.AreEqual(ids, consumed.Select(artifact => artifact.ArtifactId).ToArray());
        for (var index = 0; index < consumed.Count; index++)
        {
            var artifact = consumed[index];
            var bytes = Convert.FromBase64String(artifact.ContentBase64);
            using var document = JsonDocument.Parse(bytes);
            Assert.IsTrue(JsonElement.DeepEquals(expected[index], document.RootElement));
            Assert.AreEqual(StorageRecordSets.Digest(bytes), artifact.Digest);
            Assert.AreEqual(metadata[index].DataContract, artifact.DataContract);
            Assert.AreEqual(metadata[index].Provenance!["expansionKey"], artifact.Provenance!["expansionKey"]);
            Assert.IsNull(artifact.RecordContract);
        }
    }

    [TestMethod]
    public async Task ProjectionAnalysisReportsInvalidParametersAndKeepsDisabledStepContracts()
    {
        var context = new CurrentRequestContext();
        using var requestScope = context.PushInstance(Caller);
        var sequences = CreateSequenceService(context);
        var item = Json("""{"type":"object","properties":{"title":{"type":"string"},"description":{"type":"string"},"discard":{"type":"integer"}},"required":["title"]}""");
        var array = JsonSerializer.SerializeToElement(new { type = "array", items = item });
        var schema = JsonSerializer.SerializeToElement(new { type = "object", properties = new { items = array }, required = new[] { "items" } });
        var input = SourceSequenceService.Inline(schema, "declared/operation");
        var itemBinding = new SchemaBinding { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = item } };
        FlowCompositionCall[] calls =
        [
            new() { Disabled = true, Function = new("does-not-exist", "1.0.0", Owner) },
            new()
            {
                Function = new("json-explode-builtin", "1.0.0", Owner),
                Parameters = JsonSerializer.SerializeToElement(new { path = "/items", itemSchema = itemBinding }, JsonSerializerOptions.Web)
            },
            new() { Function = new("json-project-builtin", "1.0.0", Owner), Parameters = Json("""{"paths":["/title","/description"]}""") }
        ];
        var request = new SourceSequenceRequest(Owner, ResourceNamespace.Default, calls, input);

        var incomplete = await sequences.AnalyzeAsync(request with { Calls = [calls[1] with { Parameters = Json("{}") }] }, default);
        Assert.IsNotNull(incomplete.Steps[0].ConfigurationError);
        Assert.IsNull(incomplete.Steps[0].Output);
        var root = await sequences.AnalyzeAsync(request with
        {
            Input = SourceSequenceService.Inline(array, "declared/operation/items"),
            Calls = [calls[1] with { Parameters = JsonSerializer.SerializeToElement(new { path = "", itemSchema = itemBinding }, JsonSerializerOptions.Web) }]
        }, default);
        Assert.IsNull(root.Steps[0].ConfigurationError);
        Assert.IsNotNull(root.Steps[0].Output);
        var malformed = await sequences.AnalyzeAsync(request with
        { Calls = [calls[2] with { Parameters = Json("""{"target":true,"paths":["/items"]}""") }] }, default);
        Assert.IsNotNull(malformed.Steps[0].ConfigurationError);
        var bypassed = await sequences.AnalyzeAsync(request with { Calls = [calls[0], calls[1], calls[2] with { Disabled = true }] }, default);
        Assert.IsTrue(bypassed.Steps[0].Disabled);
        Assert.IsTrue(bypassed.Steps[2].Disabled);
        Assert.HasCount(3, bypassed.Steps[2].ProjectionProperties);
        Assert.AreEqual(bypassed.Steps[2].Input, bypassed.Steps[2].Output);
    }

    private static SourceSequenceService CreateSequenceService(CurrentRequestContext context)
    {
        const string version = "1.0.0";
        var execution = new NativeFunctionExecutionContext();
        var engines = new (string Name, INativeTransformationFunction Engine)[]
        {
            ("json-explode-builtin", new JsonExplodeFunction(null!, null!, null!, null!, execution)),
            ("json-project-builtin", new JsonProjectContentFunction(null!, null!, null!, null!, execution)),
            ("artifact-explode-builtin", new ArtifactExplodeFunction(null!, null!, context, context, execution))
        };
        var kind = new FunctionKindResource
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = FunctionResourceKinds.FunctionKind,
            ScopeRef = Owner,
            Uid = Guid.NewGuid(),
            Metadata = new() { Name = "native" },
            Definition = new("Native", [new(version, "native", TransformationFunctionService.NativeDefinitionSchema)])
        };
        var store = new Mock<IResourceStore>(MockBehavior.Loose);
        var policy = new Mock<IResourceAccessPolicyService>(MockBehavior.Loose);
        store.Setup(r => r.GetExactAsync<FunctionKindResource>(new(Owner, kind.Namespace, kind.Kind, kind.Name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoredResource<FunctionKindResource>(kind, "native", DateTimeOffset.UnixEpoch));
        AllowUse(policy, kind);
        foreach (var (name, engine) in engines)
        {
            var function = new TransformationFunctionResource
            {
                ApiVersion = ResourceApiVersions.CoreV1,
                Kind = FunctionResourceKinds.TransformationFunction,
                ScopeRef = Owner,
                Uid = Guid.NewGuid(),
                Metadata = new() { Name = name },
                Definition = new(name, [new(version, new(kind.Name, version, Owner, kind.Namespace, kind.Uid),
                    JsonSerializer.SerializeToElement(new { implementation = new { id = engine.Descriptor.Id, version = engine.Descriptor.Version } }))])
            };
            store.Setup(r => r.GetExactAsync<TransformationFunctionResource>(new(Owner, function.Namespace, function.Kind, function.Name),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new StoredResource<TransformationFunctionResource>(function, name, DateTimeOffset.UnixEpoch));
            AllowUse(policy, function);
        }
        var formats = new SchemaFormatRegistry([new BuiltinJsonSchemaFormatHandler()]);
        var bindings = new ManagementSchemaBindingResolver(null!, null!, formats);
        var functions = new TransformationFunctionService(store.Object, null!, policy.Object,
            new NativeFunctionRegistry(engines.Select(engine => engine.Engine)), execution, bindings, formats);
        return new SourceSequenceService(new FlowService(null!, TimeProvider.System, [], bindings, functions: functions), functions, bindings);
    }

    private static void AllowUse(Mock<IResourceAccessPolicyService> policy, Resource resource) =>
        policy.Setup(r => r.EvaluateAsync(new(resource.Uid, Owner, resource.Namespace, resource.Kind, resource.Generation), Owner,
                ResourceAccessAction.Use, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResourceAccessDecision(true, ResourceAccessDecisionReasons.SameScope));

    private static JsonElement Json(string value) => JsonSerializer.Deserialize<JsonElement>(value);
}
