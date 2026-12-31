using System.Text.Json;
using Agentstration.Bootstrap.Contracts;
using Agentstration.DataSources;
using Agentstration.DataSources.Contracts;
using Agentstration.Identity.Contracts;
using Agentstration.Knowledge.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DataSourceDatasetTests
{
    [TestMethod]
    [DataRow("planned-reactivation", true)]
    [DataRow("disabled-managed", false)]
    [DataRow("disabled-independent", false)]
    [DataRow("active-independent", true)]
    [DataRow("wrong-publication", false)]
    public async Task BootstrapQueryOfferRequiresAnActiveRelayOrItsExactPlannedReactivation(string scenario, bool allowed)
    {
        var catalog = Directory.CreateTempSubdirectory("query-relay-bootstrap-");
        try { await CheckQueryRelayPlanAsync(catalog, scenario, allowed); }
        finally { catalog.Delete(recursive: true); }
    }

    private static async Task CheckQueryRelayPlanAsync(DirectoryInfo catalog, string scenario, bool allowed)
    {
        var managed = scenario is "planned-reactivation" or "disabled-managed" or "wrong-publication";
        var planActivation = scenario is "planned-reactivation" or "wrong-publication";
        var profile = catalog.CreateSubdirectory("query-knowledge");
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "profile.yaml"), """
            apiVersion: agentstration.io/v1
            kind: BootstrapProfile
            metadata: { name: query-knowledge }
            definition: { displayName: Query Knowledge, targetScope: instance }
            """);
        await using var factory = Factory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Agentstration:Bootstrap:Path", catalog.FullName);
            builder.UseSetting("Agentstration:Aep:SecretAccess:PublicBaseUrl", "http://localhost");
        });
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

        var tools = factory.Services.GetRequiredService<DataSourceQueryToolService>();
        var resources = factory.Services.GetRequiredService<IResourceStore>();
        ResourceReference selected;
        if (managed)
        {
            var active = await tools.SetExposureAsync(defaultQuery, true, null, default);
            Assert.IsNotNull(active.Tool);
            selected = active.Tool;
            var publishedQuery = (await queries.VersionsAsync(Owner, defaultQuery.Namespace, defaultQuery.Name, default)).Single();
            var receipt = await tools.ReadPublishedExposureAsync(defaultQuery, default);
            Assert.IsNotNull(receipt);
            Assert.HasCount(3, receipt);
            var queryEvidence = receipt.Single(item => item.Kind == DataSourceResourceKinds.DataSourceQueryVersion);
            Assert.AreEqual(publishedQuery.Uid, queryEvidence.Uid);
            Assert.AreEqual(publishedQuery.Version, queryEvidence.Version);
            var disabled = await tools.SetExposureAsync(defaultQuery, false, null, default);
            Assert.IsFalse(disabled.Enabled);
            Assert.AreEqual(selected, disabled.Tool);
            if (scenario == "wrong-publication") selected = new(selected.Name + "-different", selected.ScopeRef, selected.Namespace);
        }
        else
        {
            var reference = new DataSourceQueryReference
            {
                Query = new(defaultQuery.Name, Owner, defaultQuery.Namespace),
                QueryUid = defaultQuery.Uid
            };
            const string name = "review-eight-independent";
            selected = await tools.PublishAsync(reference, new(name, "Locally published titles", "1.0.0"), default);
            var definitions = factory.Services.GetRequiredService<ToolDefinitionService>();
            var owner = (await definitions.GetExactAsync(name, source.Namespace, Owner, default))!;
            var address = new ScopedResourceAddress(Owner, source.Namespace, ToolResourceKinds.Tool, selected.Name);
            var before = (await resources.GetExactAsync<ToolResource>(address, default))!.Value;
            await tools.ValidateRetainedUseAsync(before, source, default);
            if (scenario == "disabled-independent")
            {
                _ = await definitions.SetEnabledAsync(Owner, name, source.Namespace, false, owner.ETag, default);
                var current = (await resources.GetExactAsync<ToolResource>(address, default))!.Value;
                Assert.IsTrue(current.Definition.Enabled);
                Assert.AreEqual(before.Uid, current.Uid);
                Assert.AreEqual(before.Generation, current.Generation);
                var invocation = await Assert.ThrowsExactlyAsync<ToolDefinitionInvocationException>(() =>
                    definitions.GetInvocationAsync(current.Definition.ExternalId!, source.Namespace, default, Owner));
                Assert.AreEqual("tool_definition_disabled", invocation.Code);
                var stale = await Assert.ThrowsExactlyAsync<DataSourceValidationException>(() =>
                    tools.ValidateRetainedUseAsync(current, source, default));
                Assert.AreEqual("data_source_query_unavailable", stale.Code);
            }
        }

        if (planActivation)
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "10-exposure.yaml"), """
                apiVersion: agentstration.io/v1
                kind: DataSourceQueryExposure
                metadata: { name: direct-query-source }
                definition: {}
                """);
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "20-knowledge.yaml"), """
            apiVersion: agentstration.io/v1
            kind: Knowledge
            metadata: { name: query-knowledge }
            definition:
              publish: 1.0.0
              content:
                displayName: Query Knowledge
                units:
                  - key: titles
                    description: Feed titles
                    required: true
                    requirements: { operations: [{ operation: query }] }
            ---
            apiVersion: agentstration.io/v1
            kind: KnowledgeBinding
            metadata: { name: query-knowledge-local }
            definition:
              knowledge: { name: query-knowledge }
              version: 1.0.0
              policy: { visibility: shared, lifetime: durable, isolation: none }
              units:
                - unit: titles
                  dataSource: { name: direct-query-source }
                  operations: [{ operation: query }]
                  publishedQueryTool: { name: SELECTED, namespace: default, scopeRef: /instance }
              toolOffers: [{ unit: titles, operation: { operation: query }, name: query }]
            """.Replace("SELECTED", selected.Name, StringComparison.Ordinal));
        var bootstrap = factory.Services.GetRequiredService<IBootstrapProfileApiService>();
        var selection = new BootstrapProfileSelection(["query-knowledge"]);
        var actor = fixture.Context.PrincipalId;
        var preview = await bootstrap.PreviewAsync(selection, actor, default);
        if (!allowed)
        {
            Assert.IsFalse(preview.CanApply);
            Assert.AreEqual(BootstrapResourceDisposition.Invalid, preview.Resources.Single(x => x.Kind == KnowledgeKinds.Binding).Disposition);
            Assert.IsNull(await resources.GetExactAsync<KnowledgeBindingResource>(
                new(Owner, ResourceNamespace.Default, KnowledgeKinds.Binding, "query-knowledge-local"), default));
            return;
        }

        Assert.IsTrue(preview.CanApply, string.Join("\n", preview.Resources.Select(x => x.Message)));
        var applied = await bootstrap.ApplyAsync(selection, preview.Digest, actor, default);
        Assert.AreEqual(BootstrapApplicationStatus.Succeeded, applied.Definition.Status, applied.Definition.Error);
        var exact = (await resources.GetExactAsync<KnowledgeBindingResource>(
            new(Owner, ResourceNamespace.Default, KnowledgeKinds.Binding, "query-knowledge-local"), default))!.Value;
        Assert.AreEqual(selected, exact.Definition.Units.Single().PublishedQueryTool);
        Assert.AreEqual("query", exact.ToolOfferPublications.Single().Operations.Single().Name);
    }
}
