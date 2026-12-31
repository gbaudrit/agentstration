using System.Text.Json;
using Agentstration.Flows;
using Agentstration.Flows.Application;
using Agentstration.Flows.Storage.Sqlite;
using Agentstration.Infrastructure.Bootstrap;
using Agentstration.Infrastructure.Declarative;
using Agentstration.ResourceManagement.Contracts;
using Agentstration.Resources;
using Agentstration.Schemas.Contracts;
using Microsoft.Extensions.DependencyInjection;

namespace Agentstration.Management.Tests;

public sealed partial class DeclarativeBootstrapTests
{
    private static readonly JsonSerializerOptions FlowBootstrapJsonOptions = new(JsonSerializerDefaults.Web);

    [TestMethod]
    public async Task FlowBootstrapAppliesDefinitionsAtEveryProfileScope()
    {
        using var directory = new TemporaryDirectory();
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSqliteFlowStorage($"Data Source={Path.Combine(directory.Path, "flow.db")};Pooling=False");
        services.AddSingleton<ISchemaBindingResolver, TestSchemaBindingResolver>();
        services.AddSingleton<FlowService>();
        await using var provider = services.BuildServiceProvider();
        var flows = provider.GetRequiredService<FlowService>();
        await flows.InitializeAsync(default);
        var handler = new FlowBootstrapResourceHandler(flows, new AlwaysValidFlowDefinitionValidator(), TimeProvider.System);
        var tenantId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        var workspaceId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        var cases = new[]
        {
            (BootstrapProfileScope.Instance, (BootstrapApplicationTarget?)null, ResourceScopeRef.Instance),
            (BootstrapProfileScope.Tenant, new BootstrapApplicationTarget(tenantId), ResourceScopeRef.Tenant(tenantId)),
            (BootstrapProfileScope.Workspace, new BootstrapApplicationTarget(tenantId, workspaceId), ResourceScopeRef.Workspace(workspaceId))
        };

        Assert.IsTrue(cases.All(value => handler.SupportsProfileScope(value.Item1)));
        foreach (var (profileScope, target, scopeRef) in cases)
        {
            var operation = new BootstrapResourceOperationContext("test", directory.Path, profileScope, target);
            var planning = new BootstrapPlanningContext();
            var document = FlowBootstrapDocument();

            var plan = await handler.PlanAsync(document, operation, planning, default);
            var applied = await handler.ApplyAsync(document, operation, default);

            Assert.AreEqual(BootstrapResourceDisposition.Create, plan.Disposition);
            Assert.AreEqual(BootstrapResourceApplyResult.Created, applied);
            var id = new FlowId(document.Metadata.Name, document.Metadata.Namespace);
            var owner = await flows.GetExactAsync(scopeRef, id, default);
            var published = await flows.GetVersionExactAsync(scopeRef, id, "1.0.0", default);
            Assert.IsNotNull(owner);
            Assert.IsNotNull(published);
            Assert.AreEqual(scopeRef, owner.Value.ScopeRef);
            Assert.AreEqual(scopeRef, published.Value.ScopeRef);
            Assert.AreEqual(id.Namespace, owner.Value.ResourceMetadata.Namespace);
            Assert.AreEqual(id.Value, owner.Value.ResourceMetadata.Name);
            Assert.AreEqual("ops", owner.Value.ResourceMetadata.Tags["team"]);
            Assert.AreEqual("initial", owner.Value.ResourceMetadata.Annotations["note"]);
            Assert.AreEqual("datasource.acquisition/v1", published.Value.Metadata[FlowMetadataKeys.Contract]);
            Assert.IsFalse(published.Value.Metadata.ContainsKey("team"));
            Assert.IsFalse(published.Value.Metadata.ContainsKey("note"));

            var updated = await flows.UpdateMetadataExactAsync(scopeRef, id,
                new(Annotations: new Dictionary<string, string> { ["note"] = "local" }), owner.Value.MetadataETag, default);
            Assert.AreEqual(BootstrapResourceApplyResult.Skipped, await handler.ApplyAsync(document, operation, default));
            var after = await flows.GetExactAsync(scopeRef, id, default);
            Assert.AreEqual(updated.Value.MetadataETag, after!.Value.MetadataETag);
            Assert.AreEqual("local", after.Value.ResourceMetadata.Annotations["note"]);
            Assert.AreEqual(published.ETag, (await flows.GetVersionExactAsync(scopeRef, id, "1.0.0", default))!.ETag);
        }
    }

    [TestMethod]
    [DataRow("tags", "null")]
    [DataRow("annotations", """{"note": null}""")]
    [DataRow("tags", """{"flow.contract": "forged"}""")]
    [DataRow("annotations", """{"agentstration.io/pack.version": "forged"}""")]
    public async Task InvalidFlowMetadataCannotBePlannedOrApplied(string property, string value)
    {
        using var directory = new TemporaryDirectory();
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSqliteFlowStorage($"Data Source={Path.Combine(directory.Path, "flow.db")};Pooling=False");
        services.AddSingleton<ISchemaBindingResolver, TestSchemaBindingResolver>();
        services.AddSingleton<FlowService>();
        await using var provider = services.BuildServiceProvider();
        var flows = provider.GetRequiredService<FlowService>();
        await flows.InitializeAsync(default);
        var handler = new FlowBootstrapResourceHandler(flows, new AlwaysValidFlowDefinitionValidator(), TimeProvider.System);
        var operation = new BootstrapResourceOperationContext("test", directory.Path, BootstrapProfileScope.Instance, null);
        var document = FlowBootstrapDocument() with
        {
            Metadata = JsonSerializer.Deserialize<ResourceMetadata>(
                $$"""{"name":"bootstrap-flow","{{property}}":{{value}}}""", FlowBootstrapJsonOptions)!
        };

        var planning = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            handler.PlanAsync(document, operation, new BootstrapPlanningContext(), default));
        var applying = await Assert.ThrowsExactlyAsync<FlowValidationException>(() =>
            handler.ApplyAsync(document, operation, default));
        Assert.AreEqual("invalid_flow_metadata", planning.Code);
        Assert.AreEqual(planning.Code, applying.Code);
        Assert.IsNull(await flows.GetExactAsync(ResourceScopeRef.Instance, new("bootstrap-flow"), default));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProfilePublishesProcessInputsAndReusesTheVersionOnReapplication(bool explicitPorts)
    {
        using var directory = new TemporaryDirectory();
        var profile = Directory.CreateDirectory(Path.Combine(directory.Path, "flow-process"));
        var activation = explicitPorts ? ", targetInput: input" : "";
        var result = explicitPorts ? ", targetInput: result" : "";
        await File.WriteAllTextAsync(Path.Combine(profile.FullName, "10-flow.yaml"), $$"""
            apiVersion: agentstration.io/v1
            kind: Flow
            metadata:
              name: process-fixture
            definition:
              version: 1.0.0
              spec:
                flowKind: workflow
                entryNodeId: input
                nodes: [{ id: input, kind: input }]
                edges: []
              graph:
                entryStep: input
                steps:
                  - { type: input, name: input }
                  - { type: foreach, name: loop }
                  - { type: transform, name: item, mapping: "${input}" }
                  - { type: output, name: completed, outcome: success }
                transitions:
                  - { id: start, fromStep: input, event: completed, toStep: loop{{activation}} }
                  - { id: process, fromStep: loop, event: process, toStep: item }
                  - { id: return, fromStep: item, event: completed, toStep: loop{{result}} }
                  - { id: done, fromStep: loop, event: completed, toStep: completed }
              publish: true
              activate: true
            """);

        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddSqliteFlowStorage($"Data Source={Path.Combine(directory.Path, "flow.db")};Pooling=False");
        services.AddSingleton<ISchemaBindingResolver, TestSchemaBindingResolver>();
        services.AddSingleton<FlowService>();
        await using var provider = services.BuildServiceProvider();
        var flows = provider.GetRequiredService<FlowService>();
        await flows.InitializeAsync(default);
        var validator = new FlowGraphValidator(new NoFlowReferences());
        var handler = new FlowBootstrapResourceHandler(flows, validator, TimeProvider.System);
        var bootstrap = ServiceForProfiles(directory.Path, handler, ["flow-process"]);

        var selection = new BootstrapProfileSelection(["flow-process"]);
        var preview = await bootstrap.PreviewAsync(selection, default);
        Assert.IsTrue(preview.CanApply, preview.Resources.Single().Message);
        Assert.AreEqual(BootstrapResourceDisposition.Create, preview.Resources.Single().Disposition);
        var installed = await bootstrap.ExecuteAsync(selection, default);
        Assert.IsNull(installed.Error);
        Assert.AreEqual(BootstrapResourceDisposition.Create, installed.Resources.Single().Disposition);
        var id = new FlowId("process-fixture");
        var published = await flows.GetVersionExactAsync(ResourceScopeRef.Instance, id, "1.0.0", default);
        Assert.IsNotNull(published);
        var graph = published.Value.Graph!;
        Assert.AreEqual(explicitPorts ? "result" : null, graph.Transitions.Single(edge => edge.Id == "return").TargetInput);
        Assert.AreEqual(explicitPorts ? "input" : null, graph.Transitions.Single(edge => edge.Id == "start").TargetInput);
        Assert.AreEqual(FlowDefinitionHash.Compute(graph), published.Value.DefinitionHash);

        var repeated = await bootstrap.ExecuteAsync(selection, default);
        Assert.IsNull(repeated.Error);
        Assert.AreEqual(BootstrapResourceDisposition.Skip, repeated.Resources.Single().Disposition);
        var reapplied = await flows.GetVersionExactAsync(ResourceScopeRef.Instance, id, "1.0.0", default);
        Assert.AreEqual(published.ETag, reapplied!.ETag);
        Assert.AreEqual(published.Value.DefinitionHash, reapplied.Value.DefinitionHash);
    }

    private static BootstrapResourceDocument FlowBootstrapDocument() => new()
    {
        ApiVersion = ResourceApiVersions.CoreV1,
        Kind = FlowResourceKinds.Flow,
        Metadata = new()
        {
            Name = "bootstrap-flow",
            Namespace = new ResourceNamespace("reports"),
            Tags = new Dictionary<string, string> { ["team"] = "ops" },
            Annotations = new Dictionary<string, string> { ["note"] = "initial" }
        },
        Definition = JsonSerializer.SerializeToElement(new DeclarativeFlowDefinition
        {
            DisplayName = "Bootstrap Flow",
            Metadata = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "datasource.acquisition/v1" },
            Version = "1.0.0",
            Spec = new DirectFlowDefinition(new FlowTargetReference(FlowTargetKind.Agent, "assistant")),
            Publish = true,
            Activate = true
        }, FlowBootstrapJsonOptions)
    };

    private sealed class AlwaysValidFlowDefinitionValidator : IFlowDefinitionValidator
    {
        public ValueTask<FlowValidationResult> ValidateAsync(
            FlowGraphDefinition definition,
            FlowValidationContext context,
            CancellationToken cancellationToken) => ValueTask.FromResult(new FlowValidationResult([]));
    }

    private sealed class NoFlowReferences : IFlowResourceReferenceResolver
    {
        public Task<bool> ExistsAsync(string resourceId, ResourceNamespace? @namespace, CancellationToken cancellationToken) =>
            Task.FromResult(false);
    }

    private sealed class TestSchemaBindingResolver : ISchemaBindingResolver
    {
        public ValueTask<SchemaBindingSnapshot> ResolveAsync(
            string path,
            SchemaBinding binding,
            SchemaBindingResolutionContext context,
            CancellationToken cancellationToken) => throw new InvalidOperationException(
                "The Flow bootstrap scope fixture does not define schema bindings.");
    }
}
