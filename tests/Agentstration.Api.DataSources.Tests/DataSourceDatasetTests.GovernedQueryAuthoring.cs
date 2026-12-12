using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.SystemGraph.Contracts;
using Agentstration.Tools;
using Agentstration.Tools.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    public async Task DirectQueryPaginatesTheSameAcquisitionAndExposesOnlyItsProjectedContract()
    {
        await using var factory = Factory();
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var schema = StructuredStorageFixture.Json("""
            {"type":"array","items":{"type":"object","properties":{
               "title":{"type":"string"},"score":{"type":"integer"},"privateNote":{"type":"string"}
            },"required":["title","score","privateNote"]}}
            """);
        var records = StructuredStorageFixture.Json("""
            [{"title":"First","score":1,"privateNote":"a"},{"title":"Second","score":2,"privateNote":"b"}]
            """);
        var fixture = await PrepareAsync(factory.Services, emptyInput: true, operationResult: records,
            declareAcquisitionOutput: false, operationOutputSchema: schema);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        var desired = Source("direct-query-source", fixture, Empty);
        var source = (await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
        {
            Definition = desired.Definition with
            { Dataset = desired.Definition.Dataset! with { Storage = null, Lifecycle = new() { AllowDirect = true } } }
        }, default)).Value;
        var queries = factory.Services.GetRequiredService<DataSourceQueryService>();
        var sourceReference = new ResourceReference(source.Name, Owner, source.Namespace);
        var defaultQuery = await queries.EnsureDefaultAsync(Owner, sourceReference, source.Uid, default);
        Assert.IsNotNull(defaultQuery);
        Assert.AreEqual("get", defaultQuery.Definition.DisplayName);
        Assert.IsTrue(defaultQuery.Definition.Selection.Direct);
        Assert.IsTrue(defaultQuery.Definition.Fields!.All(value => value.Return && value.Filter && value.Sort));

        var definition = defaultQuery.Definition with
        {
            DisplayName = "Titles",
            Fields = [new("title", Filter: true), new("score", Return: false, Sort: true)]
        };
        var preview = await queries.PreviewAsync(new(definition), default);
        Assert.HasCount(3, preview.Shape.MaterializedSchema.GetProperty("properties").EnumerateObject().ToArray());
        var projected = preview.Shape.RowSchema.GetProperty("properties").EnumerateObject().Select(value => value.Name);
        CollectionAssert.AreEqual(new[] { "title" }, projected.ToArray());
        Assert.AreEqual("title", preview.EffectiveQuery.GetProperty("$select").GetString());

        var contextScopes = factory.Services.GetRequiredService<IRequestContextScopeFactory>();
        using (contextScopes.PushInstance(fixture.Context with
        {
            Restriction = new(Guid.NewGuid(), fixture.Context.WorkspaceId, new HashSet<string> { AuthorizationPermissions.RunsRead })
        }))
        {
            await queries.PreviewAsync(new(definition), default);
            await Assert.ThrowsAsync<AuthorizationDeniedException>(() => queries.PreviewAsync(new(definition, new()), default));
        }
        var draft = await queries.CreateAsync(new()
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            ScopeRef = Owner,
            Kind = DataSourceResourceKinds.DataSourceQuery,
            Metadata = new() { Name = "only-titles" },
            Definition = definition
        }, default);
        await queries.PublishAsync(Owner, draft.Value.Namespace, draft.Value.Name, "1.0.0", draft.ETag, default);
        var reference = new DataSourceQueryReference { Query = new("only-titles", Owner, draft.Value.Namespace), QueryUid = draft.Value.Uid };
        var first = await queries.ExecuteAsync(reference, new() { PageSize = 1, Orderby = [new("score", "desc")] }, null, null, default);
        Assert.AreEqual("Second", first.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
        Assert.HasCount(1, first.Result.Page.Documents[0].Value.EnumerateObject().ToArray());
        Assert.IsNotNull(first.NextCursor);
        var next = await queries.ExecuteAsync(reference, new() { Cursor = first.NextCursor }, null, null, default);
        Assert.AreEqual(first.Result.AcquisitionUid, next.Result.AcquisitionUid);
        Assert.AreEqual("First", next.Result.Page.Documents.Single().Value.GetProperty("title").GetString());
        Assert.IsNull(next.NextCursor);
        var unauthorized = await Assert.ThrowsAsync<DataSourceValidationException>(() =>
            queries.ExecuteAsync(reference, new() { Orderby = [new("privateNote")] }, null, null, default));
        Assert.AreEqual("data_source_query_invalid", unauthorized.Code);

        var tools = factory.Services.GetRequiredService<DataSourceQueryToolService>();
        var toolSets = factory.Services.GetRequiredService<ToolSetService>();
        var exposure = await tools.SetExposureAsync(draft.Value, true, null, default);
        Assert.IsNotNull(exposure.Tool);
        var tool = (await factory.Services.GetRequiredService<IResourceStore>().GetExactAsync<ToolResource>(
            new(Owner, draft.Value.Namespace, ToolResourceKinds.Tool, exposure.Tool.Name), default))!.Value;
        Assert.AreEqual(tool.Definition.DisplayName, exposure.ToolDisplayName);
        var policies = factory.Services.GetRequiredService<IResourceAccessPolicyService>();
        var descendant = ResourceScopeRef.Workspace(fixture.Context.WorkspaceId);
        var toolIdentity = new ResourceAccessIdentity(tool.Uid, Owner, tool.Namespace, tool.Kind);
        Assert.IsFalse((await policies.EvaluateAsync(toolIdentity, descendant, ResourceAccessAction.Use, default)).Allowed);
        var queryIdentity = new ResourceAccessIdentity(draft.Value.Uid, Owner, draft.Value.Namespace, draft.Value.Kind);
        var grant = await policies.PutAsync(new(queryIdentity,
            [new(descendant, [ResourceAccessAction.Discover, ResourceAccessAction.Use])]), null, default);
        Assert.IsTrue((await policies.EvaluateAsync(toolIdentity, descendant, ResourceAccessAction.Use, default)).Allowed);
        await policies.DeleteAsync(draft.Value.Uid, grant.ETag, default);
        Assert.IsFalse((await policies.EvaluateAsync(toolIdentity, descendant, ResourceAccessAction.Use, default)).Allowed);
        var toolSchema = tool.Definition.Schema!;
        Assert.IsFalse(toolSchema.Input.GetProperty("properties").GetProperty("request").GetProperty("properties").TryGetProperty("acquisitionId", out _));
        Assert.AreEqual("title", toolSchema.Output!.Value.GetProperty("properties").GetProperty("result").GetProperty("properties")
            .GetProperty("page").GetProperty("properties").GetProperty("documents").GetProperty("items").GetProperty("properties")
            .GetProperty("value").GetProperty("properties").EnumerateObject().Single().Name);
        using var invocation = await client.PostAsJsonAsync($"/api/tools/{exposure.Tool.Name}/run?scopeRef=/instance",
            new RunToolRequest(StructuredStorageFixture.Json("""{"request":{"orderby":[{"field":"score","direction":"desc"}]}}"""), ToolRunMode.Execute));
        Assert.AreEqual(HttpStatusCode.OK, invocation.StatusCode, await invocation.Content.ReadAsStringAsync());

        var disabled = await tools.SetExposureAsync(draft.Value, false, null, default);
        Assert.IsFalse(disabled.Enabled);
        using var rejected = await client.PostAsJsonAsync($"/api/tools/{exposure.Tool.Name}/run?scopeRef=/instance",
            new RunToolRequest(Empty, ToolRunMode.Execute));
        Assert.IsFalse(rejected.IsSuccessStatusCode);
        Assert.IsTrue((await queries.GetAsync(Owner, draft.Value.Namespace, draft.Value.Name, default)).Value.Definition.Enabled);
        var reenabled = await tools.SetExposureAsync(draft.Value, true, null, default);
        Assert.AreEqual(exposure.Tool, reenabled.Tool);
        Assert.IsTrue(reenabled.Enabled);
        var revisedDraft = await queries.UpdateAsync(Owner, draft.Value.Namespace, draft.Value.Name, definition with
        { Fields = [new("title", Filter: true), new("score", Sort: true)] }, draft.ETag, default);
        var revised = await queries.PublishAsync(Owner, draft.Value.Namespace, draft.Value.Name, "2.0.0", revisedDraft.ETag, default);
        Assert.AreNotEqual(exposure.ContractDigest, revised.ContractDigest);
        Assert.AreEqual(exposure.ContractDigest, (await tools.ExposureAsync(draft.Value, default)).ContractDigest);
        var retained = await RunNamedQueryToolAsync(client, exposure.Tool);
        Assert.AreEqual("1.0.0", retained.Query.Version);
        var retainedPublication = SystemGraphIds.Publication(draft.Value.Uid, "1.0.0");
        var graph = (await client.GetFromJsonAsync<SystemGraphPage>("/api/system-graph?root=" + Uri.EscapeDataString(retainedPublication)))!;
        var dependency = graph.Relations.Single(edge => edge.Target == retainedPublication && edge.SourceField == "definition.bindings/query");
        Assert.AreEqual("latest-compatible-at", dependency.Resolution);
        Assert.AreEqual("compatible-dynamic-no-republication", dependency.Assessment);
        var exposurePath = $"/api/datasourcequeries/{draft.Value.Name}/exposure?scopeRef=/instance";
        using var adoption = await client.PutAsJsonAsync(exposurePath, new DataSourceQueryExposureRequest(true, UpdateToLatest: true));
        Assert.AreEqual(HttpStatusCode.OK, adoption.StatusCode, await adoption.Content.ReadAsStringAsync());
        var updatedTool = (await adoption.Content.ReadFromJsonAsync<DataSourceQueryExposure>())!;
        Assert.AreEqual(revised.ContractDigest, updatedTool.ContractDigest);
        Assert.AreNotEqual(exposure.Tool, updatedTool.Tool);

        var defaultTool = await tools.SetExposureAsync(defaultQuery, true, null, default);
        var setPath = $"/api/datasourcequeries/tools/set?scopeRef=/instance&sourceUid={source.Uid}";
        var set = (await client.GetFromJsonAsync<ResourceReference>(setPath))!;
        var shared = (await toolSets.GetExactAsync(Owner, source.Namespace, set.Name, default))!.Value;
        var sharedVersion = (await toolSets.GetVersionExactAsync(Owner, source.Namespace, set.Name, shared.Definition.Version, default))!.Value;
        CollectionAssert.AreEquivalent(new[] { updatedTool.Tool!.Name, defaultTool.Tool!.Name },
            sharedVersion.Members.Select(member => member.ToolName).ToArray());
        using var sync = await client.PutAsync(setPath, null);
        Assert.AreEqual(HttpStatusCode.OK, sync.StatusCode, await sync.Content.ReadAsStringAsync());
        Assert.AreEqual(shared.Generation, (await toolSets.GetExactAsync(Owner, source.Namespace, set.Name, default))!.Value.Generation);

        await tools.SetExposureAsync(draft.Value, false, null, default);
        var current = (await toolSets.GetExactAsync(Owner, source.Namespace, set.Name, default))!.Value;
        Assert.AreEqual(defaultTool.Tool, current.Definition.Members.Single().Tool);
        Assert.AreNotEqual(shared.Definition.Version, current.Definition.Version);
        await tools.SetExposureAsync(defaultQuery, false, null, default);
        var inactive = (await toolSets.GetExactAsync(Owner, source.Namespace, set.Name, default))!.Value;
        Assert.IsFalse(inactive.Definition.Enabled);
        Assert.IsEmpty(inactive.Definition.Members);
        Assert.HasCount(2, (await toolSets.GetVersionExactAsync(Owner, source.Namespace, set.Name, shared.Definition.Version, default))!.Value.Members);
    }

    [TestMethod]
    public async Task StructuredQueryDraftUsesTheMaterializedSchemaAndPreviewsAnExactAcquisition()
    {
        await using var factory = Factory().WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Agentstration:Aep:SecretAccess:PublicBaseUrl"] = "http://localhost" })));
        await using var worker = await AwpTestWorker.StartAsync(factory);
        var fixture = await PrepareAsync(factory.Services);
        using var caller = factory.Services.GetRequiredService<IRequestContextScopeFactory>().PushInstance(fixture.Context);
        using var client = factory.CreateClient();
        SelectConsoleContext(client, Owner);
        await using var storage = await StructuredStorageFixture.StartAsync(factory.Services, client, Owner, true, legacyCollections: false);
        var sourceSchema = StructuredStorageFixture.InlineSchema(StructuredStorageFixture.Json("""
            {"type":"object","properties":{"dataset":{"type":"string"}}}
            """));
        var design = await storage.AdoptAsync(factory.Services, Owner, "authoring-space", sourceSchema, ["dataset"]);
        var desired = Source("authoring-source", fixture, JsonSerializer.SerializeToElement(new { dataset = "RSS title" }));
        var source = (await factory.Services.GetRequiredService<DataSourceManagementService>().CreateAsync(desired with
        {
            Definition = desired.Definition with { Dataset = desired.Definition.Dataset! with { Storage = null, Structured = design } }
        }, default)).Value;
        var queries = factory.Services.GetRequiredService<DataSourceQueryService>();
        var reference = new ResourceReference(source.Name, Owner, source.Namespace);
        var schema = await queries.DescribeRecordSchemaAsync(reference, source.Uid, Owner, default);
        Assert.IsTrue(schema.GetProperty("properties").TryGetProperty("dataset", out _));
        var handler = factory.Services.GetServices<IBootstrapResourceHandler>().Single(value => value.Kind == "DataSourceQueryExposure");
        var declaration = new BootstrapResourceDocument
        {
            ApiVersion = ResourceApiVersions.CoreV1,
            Kind = handler.Kind,
            Metadata = new() { Name = source.Name, Namespace = source.Namespace },
            Definition = Empty
        };
        var operation = new BootstrapResourceOperationContext("query-authoring", ".", BootstrapProfileScope.Instance)
        { ActorPrincipalId = fixture.Context.PrincipalId };
        Assert.AreEqual(BootstrapResourceDisposition.Create, (await handler.PlanAsync(declaration, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Created, await handler.ApplyAsync(declaration, operation, default));
        var managed = (await queries.GetAsync(Owner, source.Namespace, DataSourceQueryService.DefaultName(source.Uid), default)).Value;
        var tools = factory.Services.GetRequiredService<DataSourceQueryToolService>();
        var exposure = await tools.ExposureAsync(managed, default);
        Assert.IsTrue(exposure.Enabled);
        Assert.IsNotNull(exposure.Tool);
        Assert.IsNotNull(await tools.GetToolSetAsync(Owner, source.Uid, default));
        Assert.AreEqual(BootstrapResourceDisposition.Skip, (await handler.PlanAsync(declaration, operation, new(), default)).Disposition);
        Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(declaration, operation, default));
        var acquired = await AcquireAsync(client, source.Name);
        var preview = await queries.PreviewAsync(new(managed.Definition with
        {
            DisplayName = "Titles",
            Fields = [new("dataset", Filter: true, Sort: true)]
        }, new() { AcquisitionId = acquired.Name }), default);
        Assert.AreEqual(acquired.Uid, preview.Result!.AcquisitionUid);
        Assert.AreEqual("RSS title", preview.Result.Page.Documents.Single().Value.GetProperty("dataset").GetString());
        Assert.HasCount(1, preview.Result.Page.Documents.Single().Value.EnumerateObject().ToArray());
        Assert.AreEqual("dataset", preview.EffectiveQuery.GetProperty("$select").GetString());
        Assert.IsNull(preview.Result.NextCursor);
    }
}
