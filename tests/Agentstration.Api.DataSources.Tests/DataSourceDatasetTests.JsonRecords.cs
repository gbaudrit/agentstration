using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.Artifacts;
using Agentstration.Artifacts.Contracts;
using Agentstration.DataSources;
using Agentstration.Flows;
using Agentstration.Identity.Contracts;
using Agentstration.Infrastructure.Storage;
using Agentstration.Knowledge;
using Agentstration.Knowledge.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas;
using Agentstration.Schemas.Contracts;
using Agentstration.Storage.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public Task JsonExplodeKeepsOneArtifactWithIndependentRecords() =>
        VerifyJsonRecordProjectionsAsync(["data-source", "binding", "postAggregate"], postgres: false);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task PostgreSqlJsonExplodePublishesIndependentRecords(bool knowledgeBinding) =>
        VerifyJsonRecordProjectionsAsync([knowledgeBinding ? "binding" : "data-source"], postgres: true);

    private async Task VerifyJsonRecordProjectionsAsync(IReadOnlyList<string> points, bool postgres)
    {
        if (postgres) StructuredStorageFixture.RequirePostgreSql();
        await using var factory = Factory().WithWebHostBuilder(b => b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services, declareAcquisitionOutput: false, operationResult: JsonSerializer.SerializeToElement(new
        { results = new[] { new { status = "degraded", value = 1 }, new { status = "healthy", value = 2 } } }));
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var structured = postgres ? await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false) : null;
        foreach (var point in points)
            await VerifyJsonRecordProjectionAsync(point, factory.Services, fixture, client, structured);
    }

    private static async Task VerifyJsonRecordProjectionAsync(string point, IServiceProvider services, Fixture fixture, HttpClient client,
        StructuredStorageFixture? structured)
    {
        var suffix = point.ToLowerInvariant();
        var storage = structured?.Reference ?? fixture.Storage;
        var explode = new FlowCompositionCall
        {
            Function = new("json-explode-builtin", "1.0.0", Owner),
            Parameters = JsonSerializer.SerializeToElement(new
            {
                path = "/results",
                itemSchema = new SchemaBinding
                { Inline = new() { Format = SchemaFormatIds.JsonSchema, Content = StructuredStorageFixture.Schema } }
            }, JsonSerializerOptions.Web)
        };
        var desired = Source("record-input-" + suffix, fixture, JsonSerializer.SerializeToElement(new { dataset = "alerts" }));
        desired = desired with
        {
            Definition = desired.Definition with
            {
                Dataset = desired.Definition.Dataset! with
                {
                    Transformations = point == "data-source" ? [explode] : []
                }
            }
        };
        var source = await services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired, default);
        var acquired = await AcquireAsync(client, source.Value.Name);
        Assert.HasCount(1, acquired.Manifest!.Artifacts);
        Assert.HasCount(point == "data-source" ? 2 : 1, acquired.Publication!.Records!.Members);
        Assert.AreEqual("object", acquired.Dataset!.OperationOutputSchema!.Value.GetProperty("type").GetString());
        var design = structured is null ? null : await structured.AdoptAsync(services, Owner, "record-space",
            StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
                {"type":"array","items":{"type":"object","properties":{"status":{"type":"string"},"value":{"type":"number"}}}}
                """)), ["status", "value"]);
        var knowledge = await services.GetRequiredService<KnowledgeSourceManagementService>().CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = KnowledgeResourceKinds.KnowledgeSource,
            ScopeRef = Owner,
            Metadata = new() { Name = "record-knowledge-" + suffix },
            Definition = new()
            {
                DisplayName = "Record knowledge",
                Output = design is null ? new(storage, new(Write: true)) : null,
                StructuredOutput = design,
                ProjectionFlow = new() { Name = "knowledge-projection-builtin", ScopeRef = Owner },
                DataSources = [new() { Name = "input", DataSource = new(source.Value.Name, Owner), Transformations = point == "binding" ? [explode] : [] }],
                Transformations = point == "postAggregate" ? [explode] : []
            }
        }, default);
        var id = new KnowledgeSourceId(knowledge.Value.Name, ScopeRef: Owner);
        await services.GetRequiredService<KnowledgeProjectionService>().StartAsync(id, new(), default);
        var snapshot = (await services.GetRequiredService<KnowledgeSnapshotService>().GetActiveAsync(id, default))!.Snapshot;
        Assert.HasCount(1, snapshot.Artifacts);
        var artifact = snapshot.Artifacts.Single();
        if (structured is not null)
        {
            Assert.HasCount(2, artifact.Content!.DataSpace!.Members);
            var result = await services.GetRequiredService<KnowledgeAccessService>().QueryDocumentsAsync(id, new()
            {
                SnapshotId = snapshot.Name,
                Query = StructuredStorageFixture.Json("""{"$filter":"value eq 2","$select":"value"}""")
            }, default);
            Assert.AreEqual(2, result.DocumentPage!.Documents.Single().Value.GetProperty("value").GetInt32());
            Assert.AreEqual(artifact.ArtifactId, result.Records.Single().ArtifactId);
            Assert.AreEqual(1, result.Records.Single().MemberOrdinal);
            return;
        }
        Assert.HasCount(2, artifact.Content!.Records!.Members);
        Assert.AreEqual("array", artifact.DataContract!.Schema!.Value.GetProperty("type").GetString());
        Assert.IsNull(artifact.DataContract.SchemaEvidence, "A collection must not claim that the item Schema describes its whole content.");
        Assert.IsTrue(JsonElement.DeepEquals(StructuredStorageFixture.Schema, artifact.RecordContract!.Schema!.Value));
        var artifactId = FlowRunArtifactId.Parse(artifact.ArtifactId);
        var member = artifact.Content.Records.Members[1];
        using var read = await client.GetAsync($"/api/artifacts/flow-run-artifacts/{artifactId}/records/{member.Id}/content");
        Assert.AreEqual(HttpStatusCode.OK, read.StatusCode, await read.Content.ReadAsStringAsync());
        var content = (await read.Content.ReadFromJsonAsync<ArtifactRecordContent>())!;
        Assert.IsTrue(content.EndOfRecord);
        using var json = JsonDocument.Parse(Convert.FromBase64String(content.ContentBase64));
        Assert.AreEqual(2, json.RootElement.GetProperty("value").GetInt32());
        using var forged = await client.GetAsync($"/api/artifacts/flow-run-artifacts/{artifactId}/records/foreign/content");
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, forged.StatusCode);
        var directory = Path.Combine(services.GetRequiredService<LocalStoragePaths>().DirectoryFor(storage),
            "publications", fixture.Context.WorkspaceId.ToString("N"));
        var files = artifact.Content.Records.Members.Select(record => Path.Combine(directory, record.Id + ".json")).ToArray();
        foreach (var file in files)
        {
            Assert.IsTrue(File.Exists(file));
            using var physical = JsonDocument.Parse(await File.ReadAllBytesAsync(file));
            Assert.AreEqual(JsonValueKind.Object, physical.RootElement.ValueKind);
            Assert.IsTrue(physical.RootElement.TryGetProperty("value", out _));
        }
        Assert.IsFalse(File.Exists(Path.Combine(directory, artifact.Content.Key.Split('/')[^1] + ".json")), "No aggregate physical file is created.");
        await Assert.ThrowsAsync<KnowledgeAccessException>(() => services.GetRequiredService<KnowledgeAccessService>()
            .DescribeDocumentsAsync(id, snapshot.Name, default));
        var whole = await services.GetRequiredService<IStoragePublicationGateway>().ReadAsync(artifact.Content, 0, 65536, default);
        using var collection = JsonDocument.Parse(whole);
        Assert.AreEqual(2, collection.RootElement.GetArrayLength());
        using var operational = services.GetRequiredService<IRequestContextScopeFactory>().Push(fixture.Context);
        var stored = await services.GetRequiredService<ArtifactManagementService>().GetFlowRunArtifactAsync(artifactId, default);
        Assert.AreEqual(2, stored!.Value.Receipt.Materialization!.Publication!.Records!.Members.Count);
        if (point == "data-source")
        {
            var records = services.GetRequiredService<ArtifactRecordService>();
            using (services.GetRequiredService<IRequestContextScopeFactory>().Push(fixture.Context with
            { Restriction = new(Guid.NewGuid(), fixture.Context.WorkspaceId, new HashSet<string> { AuthorizationPermissions.ArtifactsInspect }) }))
            {
                Assert.HasCount(2, (await records.GetAsync(artifactId, default)).Members);
                await Assert.ThrowsAsync<AuthorizationDeniedException>(() => records.ReadAsync(artifactId, member.Id, 0, 65536, default));
            }
            var otherContext = await services.GetRequiredService<ILocalEnvironmentBootstrapper>().EnsureInitializedAsync(default);
            Assert.AreNotEqual(fixture.Context.WorkspaceId, otherContext.WorkspaceId);
            using (services.GetRequiredService<IRequestContextScopeFactory>().Push(otherContext))
            {
                await Assert.ThrowsAsync<ArtifactValidationException>(() => records.GetAsync(artifactId, default));
            }
        }
    }
}
