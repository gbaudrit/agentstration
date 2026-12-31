using System.Net;
using System.Net.Http.Json;
using Agentstration.Console.Web.Features.Flows;
using Agentstration.Flows;
using Agentstration.Flows.Contracts;
using Agentstration.ResourceManagement;
using Agentstration.Resources;
using Agentstration.Web.Console;
using Agentstration.Web.FlowDesigner.Backend;

namespace Agentstration.Console.Web.Tests;

[TestClass]
public sealed class FlowDesignerBackendTests
{
    [TestMethod]
    public async Task OpensAnExplicitPublishedVersionReadOnlyWithoutCreatingOrReadingADraft()
    {
        var definition = new WorkflowFlowDefinition("input", [], [], []);
        var flow = new FlowResponse("transform", "Transform", null, "2.0.0", true, "2.0.0", definition,
            new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        { ScopeRef = ResourceScopeRef.Instance };
        var graph = new FlowGraphDefinition { EntryStep = "input", Steps = [new InputFlowStepDefinition { Name = "input" }] };
        var version = new FlowVersionResponse("transform", "1.0.0", null, definition, new Dictionary<string, string>(), DateTimeOffset.UnixEpoch, graph);
        var requests = new List<string>();
        using var http = new HttpClient(new StubHandler(request =>
        {
            requests.Add(request.Method + " " + request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK) { Content = request.RequestUri.AbsolutePath.EndsWith("/versions/1.0.0", StringComparison.Ordinal) ? JsonContent.Create(version) : JsonContent.Create(flow) };
        }))
        { BaseAddress = new Uri("http://localhost/") };
        IFlowDesignerBackend backend = new FlowDesignerBackend(new FlowApiClient(http));
        var target = new FlowDesignerTarget(ResourceNamespace.Default, "transform", ResourceScopeRef.Instance, "1.0.0");
        var loaded = await backend.LoadAsync(target, default);
        Assert.IsTrue(loaded.IsReadOnly);
        Assert.AreEqual("1.0.0", loaded.PublishedVersion);
        StringAssert.Contains(loaded.Source, "entryStep: input");
        Assert.DoesNotContain("apiVersion:", loaded.Source);
        var source = ResourceManifestSerializer.FromYaml<FlowGraphDefinition>(loaded.Source);
        Assert.AreEqual("input", source.EntryStep);
        Assert.IsInstanceOfType<InputFlowStepDefinition>(source.Steps.Single());
        CollectionAssert.AreEqual(new[] { "GET /api/flows/transform", "GET /api/flows/transform/versions/1.0.0" }, requests);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => backend.SaveDraftAsync(target, new("Transform", null, null, graph), "etag", default));
        Assert.HasCount(2, requests);
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ManagedVersionsUseCurrentDescriptiveMetadataAndNeverOpenOrWriteDrafts(bool extension, bool namespaced)
    {
        var ns = namespaced ? new ResourceNamespace("publisher") : ResourceNamespace.Default;
        var definition = new WorkflowFlowDefinition("input", [], [], []);
        var configuration = new Dictionary<string, string> { [FlowMetadataKeys.Contract] = "sample/v1" };
        var metadata = new ResourceMetadata
        {
            Name = "sample",
            Namespace = ns,
            Annotations = new Dictionary<string, string> { ["note"] = "current" }
        };
        var flow = new FlowResponse("sample", "Sample", null, "1.0.0", true, "1.0.0", definition,
            configuration, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch)
        {
            ScopeRef = ResourceScopeRef.Instance,
            Namespace = ns,
            Metadata = metadata,
            Governance = extension
                ? ResourceGovernance.Extension("/instance/ExtensionBundleInstallation/sample", "Sample.Extension", "1.0.0")
                : ResourceGovernance.Pack("/instances/local/InstalledPack/sample", "publisher/sample", "1.0.0")
        };
        var graph = new FlowGraphDefinition { EntryStep = "input", Steps = [new InputFlowStepDefinition { Name = "input" }] };
        var version = new FlowVersionResponse("sample", "1.0.0", null, definition, configuration, DateTimeOffset.UnixEpoch, graph)
        { Metadata = metadata, Namespace = ns, ScopeRef = ResourceScopeRef.Instance };
        using var http = new HttpClient(new StubHandler(request =>
        {
            Assert.AreEqual(HttpMethod.Get, request.Method);
            Assert.DoesNotContain("/draft", request.RequestUri!.AbsolutePath);
            return new(HttpStatusCode.OK)
            {
                Content = request.RequestUri.AbsolutePath.EndsWith("/versions/1.0.0", StringComparison.Ordinal)
                    ? JsonContent.Create(version) : JsonContent.Create(flow)
            };
        }))
        { BaseAddress = new Uri("http://localhost/") };
        var backend = new FlowDesignerBackend(new FlowApiClient(http));
        var target = new FlowDesignerTarget(ns, flow.Id, flow.ScopeRef);
        var loaded = await backend.LoadAsync(target, default);
        Assert.IsTrue(loaded.IsReadOnly);
        Assert.AreEqual("current", loaded.Resource.Metadata.Annotations["note"]);
        Assert.AreEqual("sample/v1", loaded.Resource.Configuration[FlowMetadataKeys.Contract]);
        Assert.DoesNotContain("current", loaded.Source);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            backend.SaveDraftAsync(target, new("Sample", null, null, graph), "etag", default));
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            backend.ReplaceSourceAsync(target, new("entryStep: input"), "etag", default));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> factory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(factory(request));
    }
}
